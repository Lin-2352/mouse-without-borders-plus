using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using BenchmarkDotNet.Running;
using MwbPlus.Benchmarks;

Console.WriteLine($"Concentus encoder runtime type: {AudioBenchmarks.EncoderType()}");

if (args.Contains("relay"))
{
    await RelayHarness.RunAsync(args.Contains("--smoke"), args.Contains("--rust"), args.Contains("--fast-poll"));
    return 0;
}

if (args.Contains("--smoke"))
{
    // Proves every [Benchmark] method executes once (setup, one call per Params value, cleanup) without BenchmarkDotNet.
    int ran = 0;
    foreach (var type in typeof(AudioBenchmarks).Assembly.GetTypes().Where(t => t.GetMethods().Any(m => m.GetCustomAttribute<BenchmarkAttribute>() is not null)))
    {
        var paramsFields = type.GetFields().Where(f => f.GetCustomAttribute<ParamsAttribute>() is not null).ToList();
        var variants = paramsFields.Count == 0 ? [Array.Empty<(FieldInfo, object)>()] :
            paramsFields[0].GetCustomAttribute<ParamsAttribute>()!.Values.Select(v => new[] { (paramsFields[0], v!) }).ToArray();
        foreach (var variant in variants)
        {
            var inst = Activator.CreateInstance(type)!;
            foreach (var (f, v) in variant) f.SetValue(inst, v);
            Invoke<GlobalSetupAttribute>(type, inst);
            foreach (var m in type.GetMethods().Where(m => m.GetCustomAttribute<BenchmarkAttribute>() is not null))
            {
                foreach (var setup in type.GetMethods().Where(s => s.GetCustomAttribute<IterationSetupAttribute>() is { } a && (a.Targets is null || a.Targets.Contains(m.Name))))
                    setup.Invoke(inst, null);
                var result = m.Invoke(inst, null);
                Console.WriteLine($"smoke ok: {type.Name}.{m.Name}{(variant.Length > 0 ? $" [{variant[0].Item2}]" : "")} -> {result?.GetType().Name ?? "void"}");
                ran++;
            }
            Invoke<GlobalCleanupAttribute>(type, inst);
        }
    }
    Console.WriteLine($"smoke: {ran} benchmark invocations executed");
    return ran > 0 ? 0 : 1;
}

// BenchmarkDotNet 0.15.8 does not recognise the net11 target framework (repo root props), so its out-of-process csproj toolchain
// throws during validation. Run in-process instead; --short selects the short job (fewer iterations).
var job = (args.Contains("--short") ? Job.ShortRun : Job.Default).WithToolchain(InProcessEmitToolchain.Instance);
var config = DefaultConfig.Instance.AddJob(job);
BenchmarkSwitcher.FromAssembly(typeof(AudioBenchmarks).Assembly).Run(args.Where(a => a != "--short").ToArray(), config);
return 0;

static void Invoke<T>(Type type, object inst) where T : Attribute
{
    foreach (var m in type.GetMethods().Where(m => m.GetCustomAttribute<T>() is not null)) m.Invoke(inst, null);
}
