using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
#if NET11_0_OR_GREATER
using BenchmarkDotNet.Toolchains.InProcess.Emit;
#endif
using Perfolizer.Horology;
using TFM.PublicSuffix.Benchmarks;

// Lookups take nanoseconds, so 100 ms iterations already average a very large number of calls. Two
// processes each, because the JIT does not arrive at equally fast code in every process.
var job = Job.Default
    .WithWarmupCount(4)
    .WithIterationCount(6)
    .WithIterationTime(TimeInterval.FromMilliseconds(100));

#if NET11_0_OR_GREATER
// BenchmarkDotNet 0.15.8 does not know .NET 11 and fails before it starts a process for it. Measuring
// inside this one avoids that. Remove this once a later version recognises the runtime.
job = job.WithToolchain(InProcessEmitToolchain.Instance);
#else
job = job.WithLaunchCount(2);
#endif

var config = DefaultConfig.Instance
    .AddJob(job)
    .AddDiagnoser(MemoryDiagnoser.Default)
    .HideColumns(Column.Error, Column.RatioSD, Column.Gen0, Column.Gen1, Column.Gen2, Column.AllocRatio);

BenchmarkSwitcher.FromAssembly(typeof(LookupBenchmarks).Assembly).Run(args, config);
