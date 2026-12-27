using RingCache.Demo;

return args.FirstOrDefault() switch
{
    null => await DemoServer.RunAsync(),
    "bench" => await Benchmark.RunAsync(),
    "balance" => Balance.Run(),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("Use no argument for the demo page, 'bench' for the benchmark or 'balance' for the ring measurements.");
    return 2;
}
