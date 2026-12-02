using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using HubPedidos.Application;
using HubPedidos.Application.Fila;
using HubPedidos.Domain;
using HubPedidos.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// Uso:
//   carga http --url http://127.0.0.1:5080 --rota criar|consultar --concorrencia 16 --duracao 15 --aquecimento 3
//   carga fila
var inv = CultureInfo.InvariantCulture;
string Arg(string nome, string padrao) { var i = Array.IndexOf(args, "--" + nome); return i >= 0 && i + 1 < args.Length ? args[i + 1] : padrao; }

if (args.FirstOrDefault() == "fila") { await ExperimentoFila.ExecutarAsync(); return; }

var url = new Uri(Arg("url", "http://127.0.0.1:5080"));
var rota = Arg("rota", "criar");
var conc = int.Parse(Arg("concorrencia", "16"), inv);
var duracao = TimeSpan.FromSeconds(double.Parse(Arg("duracao", "15"), inv));
var aquecimento = TimeSpan.FromSeconds(double.Parse(Arg("aquecimento", "3"), inv));
var taxa = double.Parse(Arg("taxa", "0"), inv); // 0 = laço fechado; >0 = taxa de chegada fixa (req/s), modelo aberto

using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = conc, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { BaseAddress = url };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "cliente:carga");
var corpo = new { cliente = "carga", regiao = "Sudeste", prioridade = "Normal", itens = new[] { new { sku = "CAB-USB", quantidade = 2, precoUnitario = 39.9m } } };

var ids = new List<string>();
if (rota == "consultar")
    for (var i = 0; i < 50; i++)
    {
        var r = await http.PostAsJsonAsync("/api/pedidos", corpo);
        ids.Add((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
    }

async Task<(double ms, int status)> Uma(int n)
{
    var t0 = Stopwatch.GetTimestamp();
    try
    {
        using var r = rota == "criar" ? await http.PostAsJsonAsync("/api/pedidos", corpo) : await http.GetAsync($"/api/v2/pedidos/{ids[n % ids.Count]}");
        await r.Content.LoadIntoBufferAsync();
        return (Stopwatch.GetElapsedTime(t0).TotalMilliseconds, (int)r.StatusCode);
    }
    catch (HttpRequestException) { return (Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 0); }
}

async Task<List<(double ms, int status)>> Fase(TimeSpan d)
{
    var t0 = Stopwatch.GetTimestamp();
    var fim = t0 + (long)(d.TotalSeconds * Stopwatch.Frequency);
    var res = new List<(double, int)>[conc];
    long proximo = -1;
    await Task.WhenAll(Enumerable.Range(0, conc).Select(async w =>
    {
        res[w] = [];
        var n = w;
        while (Stopwatch.GetTimestamp() < fim)
        {
            if (taxa > 0)
            {   // cada requisição tem horário marcado: t0 + k/taxa (evita que o gerador desacelere junto com o servidor)
                var k = Interlocked.Increment(ref proximo);
                var alvo = t0 + (long)(k / taxa * Stopwatch.Frequency);
                if (alvo >= fim) break;
                var espera = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), alvo);
                if (espera > TimeSpan.Zero) await Task.Delay(espera);
            }
            res[w].Add(await Uma(n)); n += conc;
        }
    }));
    return res.SelectMany(x => x).ToList();
}

Console.WriteLine($"Carga: rota={rota} taxa={(taxa > 0 ? taxa.ToString(inv) + " req/s" : "laço fechado")} concorrência máx.={conc} duração={duracao.TotalSeconds}s aquecimento={aquecimento.TotalSeconds}s alvo={url}");
await Fase(aquecimento);
var inicio = DateTime.UtcNow;
var sw = Stopwatch.StartNew();
var amostras = await Fase(duracao);
sw.Stop();
var ok = amostras.Where(a => a.status is >= 200 and < 400).Select(a => a.ms).Order().ToArray();
var todos = amostras.Select(a => a.ms).Order().ToArray();
double P(double[] v, double q) => v.Length == 0 ? double.NaN : v[Math.Min(v.Length - 1, (int)Math.Ceiling(q * v.Length) - 1)];
var erros = amostras.Count(a => a.status is 0 or >= 400);
Console.WriteLine($"Janela medida: {inicio:HH:mm:ss} a {DateTime.UtcNow:HH:mm:ss} UTC");
Console.WriteLine($"Requisições: {amostras.Count}  |  Throughput: {amostras.Count / sw.Elapsed.TotalSeconds:F1} req/s  |  Erros: {erros} ({100.0 * erros / Math.Max(1, amostras.Count):F2}%)");
Console.WriteLine($"Latência (todas)  p50={P(todos, .5):F2} ms  p95={P(todos, .95):F2} ms  p99={P(todos, .99):F2} ms  máx={todos.LastOrDefault():F2} ms");
Console.WriteLine($"Latência (sucesso) p50={P(ok, .5):F2} ms  p95={P(ok, .95):F2} ms  p99={P(ok, .99):F2} ms");
Console.WriteLine("Status: " + string.Join("  ", amostras.GroupBy(a => a.status).OrderBy(g => g.Key).Select(g => $"{(g.Key == 0 ? "falha-rede" : g.Key.ToString(inv))}={g.Count()}")));

internal static class ExperimentoFila
{
    /// <summary>Produz acima da capacidade com taxa controlada e compara combinações de capacidade e consumidores.</summary>
    public static async Task ExecutarAsync()
    {
        var cenarios = new (string Nome, OpcoesFila Opcoes, int LimiteBanco)[]
        {
            ("A: cap 20, 2 consumidores, Wait", new(20, BoundedChannelFullMode.Wait, 2), 2),
            ("B: cap 200, 2 consumidores, Wait", new(200, BoundedChannelFullMode.Wait, 2), 2),
            ("C: cap 20, 8 consumidores, Wait", new(20, BoundedChannelFullMode.Wait, 8), 2),
            ("D: cap 20, 2 consumidores, DropOldest", new(20, BoundedChannelFullMode.DropOldest, 2), 2),
        };
        Console.WriteLine("Produção: 600 pedidos a 300/s (2 s). Banco: 2 ms por operação, limite de 2 conexões. Cada pedido = 2 operações no consumidor.");
        Console.WriteLine($"{"Cenário",-40}{"Aceitos",8}{"Rejeit.",8}{"Descart.",9}{"Process.",9}{"Prof.máx",9}{"Prof.méd",9}{"Espera p95",12}{"Pico banco",11}{"Duração",9}");
        foreach (var (nome, opcoes, limiteBanco) in cenarios)
        {
            using var lim = new LimitadorConcorrencia(limiteBanco);
            await using var sp = new ServiceCollection()
                .AddSingleton<IRepositorioPedidos>(new RepositorioPedidosEmMemoria(TimeSpan.FromMilliseconds(2), lim))
                .AddSingleton<INotificadorPedidos, NotificadorNulo>().AddSingleton(TimeProvider.System).BuildServiceProvider();
            var repoLimitado = sp.GetRequiredService<IRepositorioPedidos>();
            var ids = new List<PedidoId>();
            for (var i = 0; i < 600; i++)
            {
                var p = new Pedido(PedidoId.Novo(), $"c{i}", Regiao.Sul, Prioridade.Normal, [ItemPedido.Criar("A", 1, 1m)], DateTimeOffset.UtcNow);
                await ((RepositorioPedidosEmMemoria)repoLimitado).AdicionarAsync(p, default); ids.Add(p.Id);
            }
            var fila = new FilaPedidos(opcoes);
            var w = new TrabalhadorFila(fila, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<TrabalhadorFila>.Instance);
            var profundidades = new List<int>();
            using var amostrador = new Timer(_ => { lock (profundidades) profundidades.Add(fila.Profundidade); }, null, 0, 20);
            var sw = Stopwatch.StartNew();
            await w.StartAsync(default);
            for (var i = 0; i < ids.Count; i++)
            {
                fila.TentarEnfileirar(ids[i]);
                var alvo = (i + 1) * 1000.0 / 300; // 300 por segundo
                var falta = alvo - sw.Elapsed.TotalMilliseconds;
                if (falta > 1) await Task.Delay(TimeSpan.FromMilliseconds(falta));
            }
            await w.StopAsync(default);
            sw.Stop();
            var m = fila.Metricas;
            var esperas = m.Esperas.Order().ToArray();
            var p95 = esperas.Length == 0 ? 0 : esperas[(int)Math.Ceiling(.95 * esperas.Length) - 1];
            int max; double med; lock (profundidades) { max = profundidades.Max(); med = profundidades.Average(); }
            Console.WriteLine($"{nome,-40}{m.Valor("aceitos"),8}{m.Valor("rejeitados"),8}{m.Valor("descartados"),9}{m.Valor("processados"),9}{max,9}{med,9:F1}{p95,10:F1}ms{lim.Pico,11}{sw.Elapsed.TotalSeconds,8:F2}s");
        }
    }
}
