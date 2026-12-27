# RingCache

A cache that is spread over several processes and asks its slow source once per missing key, however many requests arrive. C# / .NET 8.

[![CI](https://github.com/hamzashafqat123/ringcache/actions/workflows/ci.yml/badge.svg)](https://github.com/hamzashafqat123/ringcache/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/License-MIT-0e4f4a.svg)](LICENSE)

![Demo page: a fourth node has joined and taken 22.5% of the keys](docs/screenshot.jpg)

This is a reference implementation for learning and discussion. It has not run in production. See [Limits](#limits).

Author: Hamza Shafqat · https://hamza-shafqat.pages.dev

## What it does

- Splits the cached keys over all nodes. Every node can work out the owner of a key by itself.
- Accepts any request on any node. A node that does not own the key asks the owner, and only the owner loads from the source.
- Turns thousands of simultaneous requests for one missing key into one load.
- Moves only about 1/N of the keys when a node joins or leaves.
- Keeps answering when a node dies, with a limit on the extra load this puts on the source.

## Why it's interesting

- **The first guarantee is checked for every possible key, not for a sample.** Between two neighbouring points on the ring, all positions have the same owner. Checking one position per stretch covers all 2^64.
- **"One load" is counted outside the cache.** The source counts the reads it receives. In the test, 3,000 requests to three processes are held until every one of them is waiting, and then the load is released.
- **Two nodes that disagree about the owner cannot block each other.** Loading and asking the owner are separate sets of shared work, and a load never waits for another node. With one set, two nodes could wait for each other until a timeout.
- **"The load failed" and "the owner is gone" are different answers.** Only the second one makes a node go to the source itself. Otherwise a struggling source would get one more request from every node.
- **One age limit holds for all copies.** The time left travels with the value, so a copy of a copy is never older than the TTL allows.

## Architecture

```mermaid
flowchart LR
    client[Clients] -- "GET /cache/k" --> A
    client -- "GET /cache/k" --> B
    subgraph A[node-1]
        hot[Hot cache:<br/>popular keys of others]
        fetch[One fetch per key]
    end
    subgraph B[node-2, owner of k]
        main[Main cache:<br/>keys it owns]
        load[One load per key]
    end
    fetch -- "GET /peer/k" --> load
    load --> main
    load -- "one request" --> source[(Slow source)]
    fetch --> hot
```

A node looks in its own memory first. If the value is not there, the ring names the owner. The owner loads the value, all its callers wait for that one load, and the asking node passes the answer on. If a foreign key is asked for often, the node keeps a copy for a few seconds, so one popular key does not overload its owner.

[docs/DESIGN.md](docs/DESIGN.md) is a one-page tour with a sequence diagram of a stampede. The decisions are in [docs/adr](docs/adr).

## What it promises about old values

There is no strong consistency. Two nodes can return different values for the same key at the same moment.

- **Always:** a value is never served more than the TTL (60 s by default) after the load that read it began. This holds on every node, also with dead nodes and with nodes that disagree about the list.
- **After a confirmed `DELETE /cache/{key}`:** a read that starts later gets a value that was read after the invalidation began, if all nodes have the same list. Write to the source first, then invalidate.
- **After a `DELETE` that returned 502:** the nodes it names may serve the old value until it expires. Send it again.

The reasons and the exceptions are in [ADR 4](docs/adr/0004-how-old-a-value-can-be.md).

## How I know it works

| Guarantee | Test |
|---|---|
| A membership change moves about 1/N of the keys, only to or from the changed node | `HashRingTests`: 300 random clusters of 1 to 19 nodes, one node added and one removed, every stretch of the ring checked |
| The same, seen from the source | `MembershipTests`: a fourth process joins three; of 400 cached keys, only keys it took over are loaded again |
| One load per key under a stampede | `StampedeTests`: three real processes, 3,000 requests waiting at the same time for one key, and 6,000 requests for 60 keys before, during and after the loads |
| No value is older than the TTL | `StalenessTests`: 45,000 random steps with writes, slow loads, dead nodes and different node lists |
| A confirmed invalidation is seen by later reads | `StalenessTests`: 24 readers on 4 nodes during 2,000 writes and invalidations |

There are 52 tests: 46 in memory and 6 with real processes. The whole suite passed 10 times in a row. The tests with real processes also passed twice while eight busy loops kept every CPU thread occupied, and once while random nodes were frozen for up to 3 seconds, about 48 times.

Two tests failed now and then before that, and neither failure was in the cache. One checked the source's counter a moment too early. In the other, the clients had used up the local ports of the laptop, because thousands of closed connections were still waiting. The clients now close with a reset and try again if there is no free port.

**Breaking it on purpose.** `scripts/mutation-check.ps1` copies the source to a temporary folder, breaks one rule at a time and runs the tests. The tests catch all 15 changes:

| Rule removed | Caught by |
|---|---|
| The ring (owner = `hash % N` instead) | Both ring property tests, and the test with a fourth real process |
| Loads are shared | 6 unit tests, and the stampede with real processes |
| Only the owner loads | At least 7 unit tests, and the stampede with real processes |
| Look in the cache again before starting a load | Caller who just missed the end of a load |
| A failed load is not tried again by other nodes | Failure reaches every caller; owner that never answers |
| A caller who leaves does not stop the load | Impatient caller |
| A failed load frees its key | 4 tests |
| A request between nodes is never passed on | Two nodes that each think the other is the owner |
| Limit on loads for a dead owner | 100 keys of a dead owner |
| A load that overlaps an invalidation is not kept | Both invalidation tests |
| Invalidation starts at the owner | Readers during 2,000 invalidations |
| A copy keeps the age of the original | Hot copy test; random staleness test |
| The TTL starts when the load starts | Random staleness test |
| A returning node empties its cache | Node that was out of the cluster |
| Replacing an entry frees its old size | 3 LRU tests |

The first runs of this script were worth the effort: three of these changes got through. I wrote one new test and made two others stricter.

## Benchmark

Three node processes, the source and the clients on one laptop (Intel i5-8250U, 4 cores / 8 threads, 8 GB RAM, Windows 11).

```powershell
dotnet run --project src/RingCache.Demo -c Release -- bench
```

32 clients read 100 cached keys that belong to node-1, for 5 seconds per row after a warm-up:

| Read of a cached key | Per second | Median | 99th percentile |
|---|---|---|---|
| Asked at the owner | 16,854 | 1.7 ms | 5.2 ms |
| Asked at another node, which has a hot copy | 16,755 | 1.7 ms | 5.3 ms |
| Asked at another node, hot cache switched off | 8,065 | 3.6 ms | 9.0 ms |

The extra hop to the owner halves the throughput here, and the hot cache avoids it. All processes share the same 4 cores, so this says little about separate machines.

**Stampede:** 3,000 requests at once for one missing key, with a source that takes 500 ms, 10 rounds. Each round caused 1 load. No request failed. The last answer of a round came after 635 ms (median) and 688 ms (worst).

This is one run on a laptop that was also doing other work.

## Tech stack

C# 12, .NET 8, ASP.NET Core minimal APIs, Swagger, xUnit. No cache library and no database. `RingCache.Core` has no dependencies at all.

## API overview

Swagger UI is at `/swagger` on every node.

| Method | Path | Purpose |
|---|---|---|
| GET | `/cache/{key}` | Read a key. Any node can be asked. |
| DELETE | `/cache/{key}` | Make every node drop its copy. |
| GET | `/status` | List of nodes, counters and memory use of this node. |
| PUT | `/cluster` | Give this node a newer list: `{"version": 2, "nodes": [{"id": "node-1", "url": "http://..."}]}`. |
| GET | `/health` | The process is up. |
| GET, DELETE | `/peer/{key}` | Used between nodes. Never passed on. |

An answer names the node that gave it, the owner of the key and where the value came from, in `X-RingCache-Node`, `X-RingCache-Owner` and `X-RingCache-Via` (`hit`, `hot`, `load`, `owner` or `fallback`). Values are plain bytes.

| Error | Meaning |
|---|---|
| 400 | The key or the list of nodes is not valid. |
| 404 | The source has no such key. |
| 409 | This node already has a newer or a different list. |
| 502 | The load failed or took too long, or an invalidation did not reach every node. |
| 503 | This node has not been given a list yet. |

Errors are `application/problem+json`. Any HTTP service can be the source: a node calls `GET {SourceUrl}{key}`, takes 200 as the value and 404 as "no such key".

## Run locally

Needs the .NET 8 SDK and nothing else. From this folder in PowerShell:

```powershell
dotnet run --project src/RingCache.Demo -c Release
```

This starts a slow source and three node processes on ports 8218, 8228 and 8238, reads 60 example keys and serves the demo page at http://127.0.0.1:8208. Add a node, crash one, and press the stampede button. Ports 8248 and 8258 are for the nodes you add. Ctrl+C stops everything.

With the demo running, in a second window:

```powershell
curl.exe -i http://127.0.0.1:8228/cache/product:1
curl.exe -X DELETE http://127.0.0.1:8218/cache/product:1
curl.exe http://127.0.0.1:8208/stats/product:1
```

The last line asks the source how often it was read for that key.

## Run tests

```powershell
dotnet test RingCache.sln -c Release
```

The mutation check takes about 20 minutes:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1
```

## Run with Docker

```powershell
docker compose up --build
docker compose kill node-1
```

The nodes listen on ports 8218, 8228 and 8238, the source on 8208. The demo page is not included, because it starts and stops local processes. Settings are in `.env.example`.

## Project structure

```
src/RingCache.Core     Ring, shared loads, LRU, read path. No I/O, no dependencies.
src/RingCache.Node     One node: HTTP API, calls to other nodes and to the source.
src/RingCache.Source   A slow source that counts its reads. For the demo, tests and Docker.
src/RingCache.Demo     Starts local nodes. Demo page, benchmark, ring measurements.
tests/                 Unit and property tests; tests with real processes.
scripts/               Mutation check.
docs/                  Design notes and decision records.
```

## Limits

- Nodes do not find each other or notice a dead one. Something outside sends them the list, and must send it again if a node missed it.
- "One load" needs a stable list and a running owner. With a dead owner still in the list, each running node can load a key itself, again every 5 seconds. With different lists, it is one load per opinion about the owner.
- A key that the source does not have is not remembered, so each new request for it reaches the source.
- There are no replicas. When a node dies, its share of the cache is loaded again.
- No authentication or encryption. Keep it on a trusted network.
- Keys have 1 to 200 characters: letters, digits, `.`, `_`, `:` and `-`. Values are limited to 1 MB by default.

More in [docs/DESIGN.md](docs/DESIGN.md#limits).

## What I'd add next

- A new node that asks the old owner first, so that growing the cluster does not touch the source.
- Finding members and failures with a gossip protocol.
- Refreshing popular entries just before they expire.

## Prior art

- [groupcache](https://github.com/golang/groupcache) by Brad Fitzpatrick and others is where the shape comes from: peers that are client and server at once, an owner per key, shared loads and a hot cache. Its issues gave me a checklist: a load that panics must not block its key ([#139](https://github.com/golang/groupcache/pull/139)), replacing an entry must not count its size twice ([#138](https://github.com/golang/groupcache/issues/138)), what happens when a peer dies ([#77](https://github.com/golang/groupcache/issues/77)), and requests that hop more than once ([#99](https://github.com/golang/groupcache/pull/99)). RingCache differs in several ways. groupcache values never change, so it has no expiry or invalidation; here they are half of the work. groupcache loads locally after any error from a peer; RingCache does so only if the owner gave no answer, and with a limit. groupcache copies a random tenth of the foreign values it fetches; RingCache counts requests first.
- David Karger and others, [Consistent Hashing and Random Trees](https://doi.org/10.1145/258533.258660) (1997). The ring, and the use of many points per node.
- Rajesh Nishtala and others, [Scaling Memcache at Facebook](https://www.usenix.org/conference/nsdi13/technical-sessions/presentation/nishtala) (2013). Leases address two problems, stampedes and old values stored after an invalidation. RingCache handles both inside the owner. The paper's Gutter pool, with its short-lived entries, shaped what happens when an owner is down.
- The hash is [FNV-1a](http://www.isthe.com/chongo/tech/comp/fnv/) followed by the finalizer of [MurmurHash3](https://github.com/aappleby/smhasher), both written from their public definitions.

No code was copied from any of these.
