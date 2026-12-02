using System.Globalization;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using HubPedidos.Application.Importacao;

BenchmarkRunner.Run<ImportacaoBench>();

[MemoryDiagnoser]
[SimpleJob(warmupCount: 5, iterationCount: 15)]
public class ImportacaoBench
{
    private string _texto = "";
    private byte[] _bytes = [];

    [Params(100, 10_000)] public int Linhas { get; set; }

    [GlobalSetup]
    public void Preparar()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < Linhas; i++)
            sb.Append(CultureInfo.InvariantCulture, $"cliente{i};Sul;Normal;SKU{i}:{i % 9 + 1}:{i % 50 + 0.99m}|ACESS:1:12.5\n");
        _texto = sb.ToString(); _bytes = Encoding.UTF8.GetBytes(_texto);
    }

    [Benchmark(Baseline = true)] public int Baseline() => ImportadorBaseline.Importar(_texto).Count;
    [Benchmark] public int Span() => ImportadorSpan.Importar(_texto).Count;
    [Benchmark] public async Task<int> Incremental()
    {
        var n = 0;
        await foreach (var _ in new ImportadorIncremental().LerAsync(new MemoryStream(_bytes))) n++;
        return n;
    }
}
