using BenchmarkDotNet.Running;

namespace OpenAutoMapper.Benchmarks.Sql;

public static class Program
{
    public static void Main(string[] args) => BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
}
