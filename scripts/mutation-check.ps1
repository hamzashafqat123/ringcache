# Breaks one rule at a time, in a temporary copy of the source, and checks that the tests notice.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1 [-From 1]
param([int]$From = 1)

$ErrorActionPreference = 'Stop'
$env:MSBUILDDISABLENODEREUSE = '1'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) "ringcache-mutants-$PID"
$core = 'src\RingCache.Core'

# Cluster: also run this test with real processes.
$mutants = @(
    @{ Name = 'Owner is hash % N'; File = 'HashRing.cs'; Cluster = 'MembershipTests'
       Edits = @(, @('return _owners[index == _positions.Length ? 0 : index];', 'return Nodes[(int)(position % (ulong)Nodes.Count) + (index * 0)];')) }
    @{ Name = 'Loads are not shared'; File = 'CacheNode.cs'; Cluster = 'Requests_for_many_keys'
       Edits = @(, @('_loads.RunAsync(key, flight => LoadFromSourceAsync(key, flight), caller);', 'LoadFromSourceAsync(key, new Flight<CacheReply>());')) }
    @{ Name = 'Any node loads, not only the owner'; File = 'CacheNode.cs'; Cluster = 'Requests_for_many_keys'
       Edits = @(, @('if (!IsAvoided(owner))', 'if (owner.Length == 0)')) }
    @{ Name = 'No second look at the cache before a load'; File = 'CacheNode.cs'
       Edits = @(, @("if (FindHere(key) is { } stored)`n        {`n            return stored;`n        }`n`n        var mine", 'var mine')) }
    @{ Name = 'A failed load is tried again by every node'; File = 'CacheNode.cs'
       Edits = @(, @('when (e is PeerUnavailableException || limit.IsCancellationRequested)
            {
                Interlocked.Increment', 'when (e is PeerUnavailableException or LoadFailedException)
            {
                Interlocked.Increment')) }
    @{ Name = 'The first caller''s cancellation stops the load'; File = 'CacheNode.cs'
       Edits = @(, @('flight => LoadFromSourceAsync(key, flight), caller)', 'flight => LoadFromSourceAsync(key, flight).WaitAsync(caller), caller)')) }
    @{ Name = 'A failed flight stays behind'; File = 'SingleFlight.cs'
       Edits = @(, @("            Remove(key, flight);`n            flight.Result.SetException(e);", '            flight.Result.SetException(e);')) }
    @{ Name = 'A node passes a peer''s request on'; File = 'CacheNode.cs'
       Edits = @(, @('return FindHere(key) ?? await LoadAsync(key, caller).ConfigureAwait(false);', 'return await GetAsync(key, caller).ConfigureAwait(false);')) }
    @{ Name = 'No limit on fallback loads'; File = 'CacheNode.cs'
       Edits = @(, @('await _fallbackSlots.WaitAsync(limit.Token).ConfigureAwait(false);', '')) }
    @{ Name = 'A load that overlaps an invalidation is kept'; File = 'CacheNode.cs'
       Edits = @(, @('!flight.Forgotten && ', '')) }
    @{ Name = 'Invalidation does not start at the owner'; File = 'CacheNode.cs'
       Edits = @(@('{ await TellAsync(members[owner], key).ConfigureAwait(false) }', '()'), @('.Where(peer => peer.Id != owner)', '')) }
    @{ Name = 'A hot copy ignores the age of the original'; File = 'CacheNode.cs'
       Edits = @(, @('Earlier(Now + _options.HotTtl, asked + reply.FreshFor)', 'Now + _options.HotTtl')) }
    @{ Name = 'The TTL starts when the load ends'; File = 'CacheNode.cs'
       Edits = @(, @('? began + (', '? Now + (')) }
    @{ Name = 'A returning node keeps its old values'; File = 'CacheNode.cs'
       Edits = @(, @('if (!current.Contains(Id) || !next.Contains(Id) || next.Version != current.Version + 1)', 'if (next.Version < 0)')) }
    @{ Name = 'Replacing an entry counts its size twice'; File = 'LruCache.cs'
       Edits = @(, @('                Unlink(old);', '                _byUse.Remove(old);')) }
)

function Invoke-Tests([string]$Project, [string]$Filter) {
    $arguments = @('test', (Join-Path $work "tests\$Project"), '-c', 'Release', '--no-build', '--nologo')
    if ($Filter) { $arguments += @('--filter', "FullyQualifiedName~$Filter") }
    $output = & dotnet @arguments
    @($output | Where-Object { $_ -match '^\s+Failed ' } | ForEach-Object { ($_ -replace '^\s+Failed ([\w.]+\.)?(\w+).*', '$2') } | Select-Object -Unique)
}

$missed = 0
New-Item -ItemType Directory -Force $work | Out-Null
try {
    foreach ($item in 'Directory.Build.props', '.editorconfig') { Copy-Item (Join-Path $root $item) $work }
    foreach ($folder in 'src', 'tests') {
        robocopy (Join-Path $root $folder) (Join-Path $work $folder) /E /XD bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
    }

    foreach ($mutant in $mutants | Select-Object -Skip ($From - 1)) {
        $path = Join-Path $work (Join-Path $core $mutant.File)
        $original = [IO.File]::ReadAllText($path)
        $source = $original.Replace("`r`n", "`n")
        foreach ($edit in $mutant.Edits) {
            $old = $edit[0].Replace("`r`n", "`n")
            if (([regex]::Matches($source, [regex]::Escape($old))).Count -ne 1) {
                throw "Mutant '$($mutant.Name)' no longer matches exactly one place in $($mutant.File)."
            }

            $source = $source.Replace($old, $edit[1])
        }

        [IO.File]::WriteAllText($path, $source)
        $projects = @('RingCache.Tests')
        if ($mutant.Cluster) { $projects += 'RingCache.ClusterTests' }
        foreach ($project in $projects) {
            $build = dotnet build (Join-Path $work "tests\$project") -c Release -m:1 --nologo -v q -p:TreatWarningsAsErrors=false -p:EnforceCodeStyleInBuild=false -p:UseSharedCompilation=false
            if ($LASTEXITCODE -ne 0) { $build | Select-Object -Last 5; throw "Mutant '$($mutant.Name)' does not compile." }
        }

        $failed = @(Invoke-Tests 'RingCache.Tests')
        "$($mutant.Name): $($failed.Count) unit tests failed"
        $failed | ForEach-Object { "    $_" }
        if ($failed.Count -eq 0) { '    NOT CAUGHT'; $missed++ }
        if ($mutant.Cluster) {
            $failed = @(Invoke-Tests 'RingCache.ClusterTests' $mutant.Cluster)
            if ($failed.Count -eq 0) { '    NOT CAUGHT with real processes'; $missed++ }
            $failed | ForEach-Object { "    with real processes: $_" }
        }

        [IO.File]::WriteAllText($path, $original)
    }
}
finally {
    Remove-Item -Recurse -Force $work
}

"$($mutants.Count - $From + 1) mutants, $missed not caught"
exit $missed
