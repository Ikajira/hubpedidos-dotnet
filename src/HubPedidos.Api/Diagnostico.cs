using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;
using HubPedidos.Application;
using HubPedidos.Application.Fila;

namespace HubPedidos.Api;

/// <summary>
/// Coleta local ligada por configuração (Diagnostico:Pasta). Lê os mesmos EventCounters "System.Runtime"
/// que o dotnet-counters consome e registra spans (Activity) da aplicação e do ASP.NET Core para análise de trace.
/// </summary>
public sealed class ColetorDiagnostico(IConfiguration cfg, FilaPedidos fila) : IHostedService, IDisposable
{
    private OuvinteCounters? _counters;
    private ActivityListener? _spans;
    private Timer? _amostrador;
    private readonly ConcurrentQueue<Span> _registros = new();
    private readonly ConcurrentQueue<string> _linhas = new();
    private string Pasta => cfg["Diagnostico:Pasta"]!;

    public sealed record Span(string TraceId, string SpanId, string? Pai, string Nome, DateTime Inicio, double Ms);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(cfg["Diagnostico:Pasta"])) return Task.CompletedTask;
        Directory.CreateDirectory(Pasta);
        _linhas.Enqueue("instante;contador;valor");
        _counters = new OuvinteCounters(_linhas);
        _amostrador = new Timer(_ => _linhas.Enqueue(string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:HH:mm:ss};fila-profundidade;{fila.Profundidade}")), null, 0, 1000);
        _spans = new ActivityListener
        {
            ShouldListenTo = s => s.Name is Telemetria.NomeFonte or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a => { if (_registros.Count < 500_000) _registros.Enqueue(new(a.TraceId.ToHexString(), a.SpanId.ToHexString(), a.ParentSpanId == default ? null : a.ParentSpanId.ToHexString(), Nome(a), a.StartTimeUtc, a.Duration.TotalMilliseconds)); }
        };
        ActivitySource.AddActivityListener(_spans);
        return Task.CompletedTask;
    }

    private static string Nome(Activity a) => a.Source.Name == "Microsoft.AspNetCore" ? "http " + a.DisplayName : a.DisplayName;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_counters is null) return;
        _amostrador?.Dispose(); _spans?.Dispose(); _counters.Dispose();
        await File.WriteAllLinesAsync(Path.Combine(Pasta, "counters.csv"), _linhas, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(Pasta, "trace_resumo.txt"), Resumo(), cancellationToken).ConfigureAwait(false);
    }

    private string Resumo()
    {
        var sb = new StringBuilder();
        var todos = _registros.ToList();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Spans coletados: {todos.Count}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{"Span",-34}{"Qtde",8}{"Média ms",11}{"p50",9}{"p95",9}{"p99",9}{"Soma s",10}");
        foreach (var g in todos.GroupBy(s => s.Nome).OrderByDescending(g => g.Sum(x => x.Ms)))
        {
            var v = g.Select(x => x.Ms).Order().ToArray();
            sb.AppendLine(CultureInfo.InvariantCulture, $"{g.Key,-34}{v.Length,8}{v.Average(),11:F2}{P(v, .50),9:F2}{P(v, .95),9:F2}{P(v, .99),9:F2}{v.Sum() / 1000,10:F2}");
        }
        // árvore da requisição HTTP mais lenta: onde o tempo foi gasto
        var lenta = todos.Where(s => s.Nome.StartsWith("http", StringComparison.Ordinal)).MaxBy(s => s.Ms);
        if (lenta is not null)
        {
            sb.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Requisição mais lenta: {lenta.Nome} ({lenta.Ms:F2} ms), trace {lenta.TraceId}");
            foreach (var f in todos.Where(s => s.TraceId == lenta.TraceId && s.SpanId != lenta.SpanId).OrderBy(s => s.Inicio))
                sb.AppendLine(CultureInfo.InvariantCulture, $"  +{(f.Inicio - lenta.Inicio).TotalMilliseconds,8:F2} ms  {f.Nome,-18} {f.Ms,8:F2} ms");
        }
        return sb.ToString();
    }

    private static double P(double[] ordenado, double q) => ordenado.Length == 0 ? 0 : ordenado[Math.Min(ordenado.Length - 1, (int)Math.Ceiling(q * ordenado.Length) - 1)];

    public void Dispose() { _amostrador?.Dispose(); _spans?.Dispose(); _counters?.Dispose(); }

    private sealed class OuvinteCounters(ConcurrentQueue<string> saida) : EventListener
    {
        private static readonly HashSet<string> Interesse = ["cpu-usage", "working-set", "gc-heap-size", "alloc-rate", "gen-0-gc-count", "gen-1-gc-count", "gen-2-gc-count",
            "time-in-gc", "threadpool-thread-count", "threadpool-queue-length", "threadpool-completed-items-count", "exception-count", "monitor-lock-contention-count"];

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Runtime")
                EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All, new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName != "EventCounters" || e.Payload is not [IDictionary<string, object> p, ..]) return;
            var nome = p["Name"].ToString()!;
            if (!Interesse.Contains(nome)) return;
            var valor = p.TryGetValue("Mean", out var m) ? m : p["Increment"];
            saida.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm:ss};{nome};{Convert.ToDouble(valor, CultureInfo.InvariantCulture):F2}"));
        }
    }
}
