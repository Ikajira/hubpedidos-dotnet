using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using HubPedidos.Application.Contratos;
using HubPedidos.Application.Importacao;
using HubPedidos.Domain;

// Harness de micro-benchmark (substituto local do BenchmarkDotNet, indisponível neste ambiente sem NuGet.org).
// Mesmo protocolo: aquecimento, várias iterações, média, desvio padrão, mediana e bytes alocados por operação.
// O projeto bench/HubPedidos.Bench.BDN contém a versão equivalente com BenchmarkDotNet para execução local.
Console.WriteLine("Ambiente");
Console.WriteLine($"  SDK/Runtime : {RuntimeInformation.FrameworkDescription}  |  Config: {(Debugger.IsAttached ? "Debug" : Config())}");
Console.WriteLine($"  SO          : {RuntimeInformation.OSDescription.Split('#')[0].Trim()} {RuntimeInformation.OSArchitecture}");
Console.WriteLine($"  CPU         : {Cpu()}  ({Environment.ProcessorCount} núcleos lógicos)");
Console.WriteLine($"  GC          : {(GCSettings.IsServerGC ? "Server" : "Workstation")}, latência {GCSettings.LatencyMode}");
Console.WriteLine("  Job         : aquecimento 5 iterações, 15 iterações medidas, operações por iteração ajustadas para ~100 ms");
Console.WriteLine();

var resultados = new List<(string Metodo, int Linhas, Medida M)>();
foreach (var linhas in new[] { 100, 10_000 })
{
    var texto = Lote(linhas);
    var bytes = Encoding.UTF8.GetBytes(texto);
    resultados.Add(("Baseline (string.Split)", linhas, Medir(() => ImportadorBaseline.Importar(texto).Count)));
    resultados.Add(("Span (MemoryExtensions.Split)", linhas, Medir(() => ImportadorSpan.Importar(texto).Count)));
    resultados.Add(("Incremental (Stream + ArrayPool)", linhas, Medir(() => Incremental(bytes))));
}
Console.WriteLine($"{"Método",-34} {"Linhas",7} {"Média",12} {"DesvPad",10} {"Mediana",12} {"Alocado/op",13} {"Razão",6}");
foreach (var g in resultados.GroupBy(r => r.Linhas))
{
    var baseMs = g.First().M.MediaUs;
    foreach (var (m, l, x) in g)
        Console.WriteLine($"{m,-34} {l,7:N0} {Us(x.MediaUs),12} {Us(x.DesvioUs),10} {Us(x.MedianaUs),12} {Kb(x.BytesPorOp),13} {x.MediaUs / baseMs,6:F2}");
}

// Lote pequeno x grande pelo caminho incremental: throughput e memória
Console.WriteLine();
Console.WriteLine("Fluxo incremental: lote pequeno x grande");
foreach (var linhas in new[] { 1_000, 200_000 })
{
    var bytes = Encoding.UTF8.GetBytes(Lote(linhas));
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var antes = GC.GetTotalAllocatedBytes(true);
    var sw = Stopwatch.StartNew();
    var n = Incremental(bytes);
    sw.Stop();
    var alocado = GC.GetTotalAllocatedBytes(true) - antes;
    Console.WriteLine($"  {linhas,8:N0} linhas | {bytes.Length / 1024.0 / 1024.0,6:F2} MB | {sw.Elapsed.TotalMilliseconds,8:F1} ms | {bytes.Length / 1024.0 / 1024.0 / sw.Elapsed.TotalSeconds,7:F1} MB/s | {n / sw.Elapsed.TotalSeconds,10:N0} linhas/s | alocado {alocado / 1024.0 / 1024.0,6:F1} MB (todas as threads) | pico do processo {Environment.WorkingSet / 1024 / 1024} MB");
}

// Método crítico isolado da unidade 5: classificação de pedido
Console.WriteLine();
var pedido = new Pedido(PedidoId.Novo(), "ana", Regiao.Norte, Prioridade.Normal,
    Enumerable.Range(1, 6).Select(i => ItemPedido.Criar($"S{i}", 1, 10m)), DateTimeOffset.UnixEpoch);
var cls = Medir(() => (int)ClassificadorPedido.Classificar(pedido));
Console.WriteLine($"ClassificadorPedido.Classificar (6 itens): média {cls.MediaUs * 1000:F1} ns | desvio {cls.DesvioUs * 1000:F1} ns | alocado/op {cls.BytesPorOp:F0} B");
return;

static int Incremental(byte[] bytes)
{
    var imp = new ImportadorIncremental();
    var t = Task.Run(async () => { var n = 0; await foreach (var _ in imp.LerAsync(new MemoryStream(bytes))) n++; return n; });
    return t.GetAwaiter().GetResult();
}

static Medida Medir(Func<int> f)
{
    for (var i = 0; i < 3; i++) f();
    var sw = Stopwatch.StartNew(); var ops = 0;
    while (sw.ElapsedMilliseconds < 20) { f(); ops++; }
    var porIteracao = Math.Max(1, (int)(ops * 100.0 / Math.Max(1, sw.ElapsedMilliseconds)));
    for (var i = 0; i < 5; i++) for (var j = 0; j < porIteracao; j++) f();          // aquecimento
    var amostras = new List<double>(); long bytes = 0; long totalOps = 0;
    for (var it = 0; it < 15; it++)
    {
        var aT = GC.GetTotalAllocatedBytes(true);
        var t0 = Stopwatch.GetTimestamp();
        for (var j = 0; j < porIteracao; j++) f();
        var dt = Stopwatch.GetElapsedTime(t0).TotalMicroseconds / porIteracao;
        bytes += GC.GetTotalAllocatedBytes(true) - aT; totalOps += porIteracao;
        amostras.Add(dt);
    }
    var media = amostras.Average();
    var desvio = Math.Sqrt(amostras.Sum(x => (x - media) * (x - media)) / (amostras.Count - 1));
    var ord = amostras.Order().ToList();
    return new Medida(media, desvio, ord[ord.Count / 2], (double)bytes / totalOps);
}

static string Us(double us) => us >= 1000 ? $"{us / 1000:F3} ms" : $"{us:F2} µs";
static string Kb(double b) => b >= 1024 * 1024 ? $"{b / 1024 / 1024:F2} MB" : $"{b / 1024:F1} KB";
static string Config() =>
#if DEBUG
    "Debug";
#else
    "Release";
#endif
static string Cpu()
{
    try { return File.ReadLines("/proc/cpuinfo").First(l => l.StartsWith("model name", StringComparison.Ordinal)).Split(':')[1].Trim(); }
    catch (IOException) { return RuntimeInformation.ProcessArchitecture.ToString(); }
    catch (InvalidOperationException) { return RuntimeInformation.ProcessArchitecture.ToString(); }
}
static string Lote(int linhas)
{
    var sb = new StringBuilder();
    for (var i = 0; i < linhas; i++)
        sb.Append(CultureInfo.InvariantCulture, $"cliente{i};{(Regiao)(i % 5)};{(i % 7 == 0 ? "Alta" : "Normal")};SKU{i}:{i % 9 + 1}:{i % 50 + 0.99m}|ACESS:1:12.5\n");
    return sb.ToString();
}

internal readonly record struct Medida(double MediaUs, double DesvioUs, double MedianaUs, double BytesPorOp);
