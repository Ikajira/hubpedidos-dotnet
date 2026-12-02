using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HubPedidos.Api;
using HubPedidos.Application;
using HubPedidos.Application.Contratos;
using HubPedidos.Application.Fila;
using HubPedidos.Application.Importacao;
using HubPedidos.Domain;
using HubPedidos.Infrastructure;
using HubPedidos.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static HubPedidos.Tests.Afirmar;

// Execução: dotnet run --project tests/HubPedidos.Tests -- [--repeticoes N] [--semente S] [--filtro U4]
int repeticoes = 1, semente = Environment.TickCount;
string? filtro = null;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--repeticoes") repeticoes = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
    if (args[i] == "--semente") semente = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
    if (args[i] == "--filtro") filtro = args[i + 1];
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var casos = new List<CasoTeste>();
void T(string u, string nome, Func<Task> f) => casos.Add(new(u, nome, f));
void S(string u, string nome, Action f) => casos.Add(new(u, nome, () => { f(); return Task.CompletedTask; }));

static Pedido Novo(Regiao r = Regiao.Sudeste, Prioridade p = Prioridade.Normal, int itens = 1, decimal preco = 100m, string cliente = "ana") =>
    new(PedidoId.Novo(), cliente, r, p, Enumerable.Range(1, itens).Select(i => ItemPedido.Criar($"SKU{i}", 1, preco)), DateTimeOffset.UnixEpoch);

static CriarPedidoRequest Req(string cliente = "ana", string regiao = "Sudeste", string prioridade = "Normal", int qtd = 2, decimal preco = 50m) =>
    new(cliente, regiao, prioridade, [new ItemRequest("CAB-USB", qtd, preco)]);

static string Lote(int linhas)
{
    var sb = new StringBuilder();
    for (var i = 0; i < linhas; i++)
        sb.Append(CultureInfoHelper.F($"cliente{i};{(Regiao)(i % 5)};{(i % 7 == 0 ? "Alta" : "Normal")};SKU{i}:{i % 9 + 1}:{i % 50 + 0.99m}|ACESS:{1}:{12.5m}\n"));
    return sb.ToString();
}

string Js<T>(T v) => JsonSerializer.Serialize(v, json);

// ───────────────────────── Unidade 1 ─────────────────────────
S("U1", "Records: igualdade por valor e cópia não destrutiva com 'with'", () =>
{
    var a = new ItemRequest("A1", 2, 10m);
    var b = new ItemRequest("A1", 2, 10m);
    Igual(a, b, "igualdade estrutural");
    var c = a with { Quantidade = 3 };
    Igual(2, a.Quantidade, "original preservado após with");
    Verdadeiro(c != a, "cópia alterada difere do original");
    var id = PedidoId.Novo();
    Igual(id, new PedidoId(id.Valor), "value object PedidoId");
});

foreach (var (qtd, preco, sku, valido) in new (int, decimal, string, bool)[]
         { (1, 0.01m, "A", true), (1000, 1_000_000m, "A", true), (0, 10m, "A", false), (1001, 10m, "A", false),
           (1, 0m, "A", false), (1, -1m, "A", false), (1, 10m, " ", false), (1, 10m, new string('X', 21), false) })
    S("U1", $"ItemPedido.Criar(qtd={qtd}, preço={preco}, sku={(sku.Length > 3 ? sku[..3] + "…" : $"'{sku}'")}) => {(valido ? "aceita" : "rejeita")}", () =>
    {
        if (valido) ItemPedido.Criar(sku, qtd, preco);
        else Lanca<DomainException>(() => ItemPedido.Criar(sku, qtd, preco));
    });

foreach (var (nome, pedido, esperado) in new (string, Func<Pedido?>, CategoriaProcessamento)[]
{
    ("nulo", () => null, CategoriaProcessamento.Invalido),
    ("Alta prioridade, R$ 100", () => Novo(p: Prioridade.Alta), CategoriaProcessamento.Prioritario),
    ("Alta prioridade e R$ 9.000 (ordem dos braços)", () => Novo(p: Prioridade.Alta, preco: 9000m), CategoriaProcessamento.Prioritario),
    ("total exatamente R$ 5.000 (limite)", () => Novo(preco: 5000m), CategoriaProcessamento.AltoValor),
    ("total R$ 4.999,99 (abaixo do limite)", () => Novo(preco: 4999.99m), CategoriaProcessamento.Padrao),
    ("Norte com 6 itens", () => Novo(Regiao.Norte, itens: 6), CategoriaProcessamento.Remoto),
    ("Norte com 5 itens (limite)", () => Novo(Regiao.Norte, itens: 5), CategoriaProcessamento.Padrao),
    ("Nordeste, 6 itens e R$ 6.000", () => Novo(Regiao.Nordeste, itens: 6, preco: 1000m), CategoriaProcessamento.AltoValor),
    ("Sul com 6 itens", () => Novo(Regiao.Sul, itens: 6), CategoriaProcessamento.Padrao),
})
    S("U1", $"Classificar: {nome} => {esperado}", () => Igual(esperado, ClassificadorPedido.Classificar(pedido())));

S("U1", "Catálogo: descoberta restrita, determinística e completa", () =>
{
    var c1 = CatalogoProcessadores.Descobrir(typeof(Pedido).Assembly, "HubPedidos.Domain");
    var c2 = CatalogoProcessadores.Descobrir(typeof(Pedido).Assembly, "HubPedidos.Domain");
    Igual("AltoValor,Padrao,Prioritario,Remoto", string.Join(",", c1.Categorias), "categorias");
    Igual(string.Join(",", c1.Categorias), string.Join(",", c2.Categorias), "mesma ordem em duas construções");
    Igual(2, c1.Obter(CategoriaProcessamento.AltoValor).GetType().GetCustomAttribute<ProcessadorPedidoAttribute>()!.Versao, "versão do atributo");
    Lanca<KeyNotFoundException>(() => c1.Obter(CategoriaProcessamento.Invalido));
});

foreach (var (ns, trecho) in new[] { ("HubPedidos.Tests.Ruins.Duplicado", "duplicidade"), ("HubPedidos.Tests.Ruins.SemAtributo", "sem [ProcessadorPedido]"),
                                      ("HubPedidos.Tests.Ruins.Divergente", "atributo declara"), ("HubPedidos.Tests.Ruins.SemConstrutor", "construtor público") })
    S("U1", $"Catálogo rejeita configuração inválida: {trecho}", () =>
    {
        var ex = Lanca<InvalidOperationException>(() => CatalogoProcessadores.Descobrir(typeof(FabricaHub).Assembly, ns));
        Verdadeiro(ex.Message.Contains(trecho, StringComparison.Ordinal), $"mensagem legível esperada, obtida: {ex.Message}");
    });

S("U1", "PedidoId implementa IParsable: válido, inválido e Guid vazio", () =>
{
    var id = PedidoId.Novo();
    Igual(id, PedidoId.Parse(id.ToString(), null));
    Verdadeiro(!PedidoId.TryParse("abc", null, out _), "texto inválido rejeitado");
    Verdadeiro(!PedidoId.TryParse(Guid.Empty.ToString(), null, out _), "Guid vazio rejeitado");
    Lanca<FormatException>(() => PedidoId.Parse("x", null));
});

S("U1", "Pedido não compartilha coleção mutável com quem o criou", () =>
{
    var origem = new List<ItemPedido> { ItemPedido.Criar("A", 1, 10m) };
    var p = new Pedido(PedidoId.Novo(), "ana", Regiao.Sul, Prioridade.Normal, origem, DateTimeOffset.UnixEpoch);
    origem.Add(ItemPedido.Criar("B", 1, 10m));
    Igual(1, p.Itens.Length, "itens do pedido");
});

S("U1", "Mapeador: DTO inválido não chega ao domínio e erros são listados", () =>
{
    var ex = Lanca<ValidacaoException>(() => MapeadorPedidos.ParaDominio(new CriarPedidoRequest("", "Marte", "Urgente", [new ItemRequest("", 0, 0m)]), DateTimeOffset.UnixEpoch));
    Igual(6, ex.Erros.Count, "quantidade de erros");
});

// ───────────────────────── Unidade 2 ─────────────────────────
T("U2", "Equivalência: baseline, Span e incremental produzem o mesmo resultado (1.000 linhas)", async () =>
{
    var texto = Lote(1000);
    var a = ImportadorBaseline.Importar(texto);
    var b = ImportadorSpan.Importar(texto);
    var c = new List<CriarPedidoRequest>();
    await foreach (var r in new ImportadorIncremental(tamanhoBuffer: 4096).LerAsync(new MemoryStream(Encoding.UTF8.GetBytes(texto)))) c.Add(r);
    Igual(1000, a.Count, "linhas");
    Igual(Js(a), Js(b), "baseline x span");
    Igual(Js(a), Js(c), "baseline x incremental");
});

T("U2", "Incremental: UTF-8 multibyte e linha partidos entre blocos de 7 bytes", async () =>
{
    var texto = "José Ação;Nordeste;Normal;CAFÉ:2:10.50|AÇÚCAR:1:4.99\r\nMárcia;Sul;Alta;PÃO:3:1.25\nÚltimo;Norte;Normal;X:1:1";
    var c = new List<CriarPedidoRequest>();
    await foreach (var r in new ImportadorIncremental(tamanhoBuffer: 7).LerAsync(new MemoryStream(Encoding.UTF8.GetBytes(texto)))) c.Add(r);
    Igual(Js(ImportadorBaseline.Importar(texto)), Js(c));
    Igual("José Ação", c[0].Cliente);
});

T("U2", "Pooling: limite excedido lança exceção e o buffer é devolvido", async () =>
{
    var imp = new ImportadorIncremental(tamanhoBuffer: 1024, limiteBytes: 10_000);
    await LancaAsync<LimiteExcedidoException>(async () => { await foreach (var _ in imp.LerAsync(new MemoryStream(Encoding.UTF8.GetBytes(Lote(500))))) { } });
    Igual(0, imp.AlugueisAtivos, "aluguéis ativos após falha");
});

T("U2", "Pooling: cancelamento no meio da leitura devolve o buffer", async () =>
{
    var imp = new ImportadorIncremental(tamanhoBuffer: 512, limparBuffer: true);
    using var cts = new CancellationTokenSource();
    var lidas = 0;
    await LancaAsync<OperationCanceledException>(async () =>
    {
        await foreach (var _ in imp.LerAsync(new MemoryStream(Encoding.UTF8.GetBytes(Lote(2000))), cts.Token))
            if (++lidas == 100) await cts.CancelAsync();
    });
    Igual(0, imp.AlugueisAtivos, "aluguéis ativos após cancelamento");
});

T("U2", "Entrada vazia e incompleta: as três implementações concordam", async () =>
{
    Igual(0, ImportadorBaseline.Importar("").Count, "baseline vazio");
    Igual(0, ImportadorSpan.Importar("\n\r\n").Count, "span só quebras");
    var n = 0;
    await foreach (var _ in new ImportadorIncremental().LerAsync(new MemoryStream())) n++;
    Igual(0, n, "incremental vazio");
    const string incompleta = "ana;Sul;Normal\n";            // faltou o campo de itens
    const string itemRuim = "ana;Sul;Normal;A:1\n";          // item sem preço
    foreach (var t in new[] { incompleta, itemRuim })
    {
        Lanca<FormatException>(() => ImportadorBaseline.Importar(t));
        Lanca<FormatException>(() => ImportadorSpan.Importar(t));
        await LancaAsync<FormatException>(async () => { await foreach (var _ in new ImportadorIncremental().LerAsync(new MemoryStream(Encoding.UTF8.GetBytes(t)))) { } });
    }
});

T("U2", "Fluxo grande (~100 MB gerado sob demanda) sem carregar o corpo em memória", async () =>
{
    using var origem = new FluxoGeradoStream(linhas: 1_800_000);
    var imp = new ImportadorIncremental(limiteBytes: 512L * 1024 * 1024);
    long n = 0, picoHeap = 0;
    await foreach (var _ in imp.LerAsync(origem))
        if (++n % 300_000 == 0) picoHeap = Math.Max(picoHeap, GC.GetTotalMemory(forceFullCollection: true)); // memória viva
    Igual(1_800_000L, n, "linhas lidas");
    Verdadeiro(origem.BytesEntregues > 90_000_000, $"fluxo de {origem.BytesEntregues / 1_048_576} MB");
    Verdadeiro(picoHeap < 16L * 1024 * 1024, $"memória viva chegou a {picoHeap / 1_048_576.0:F1} MB (limite do teste: 16 MB)");
    Console.WriteLine($"          fluxo de {origem.BytesEntregues / 1_048_576.0:F1} MB, pico de memória viva {picoHeap / 1_048_576.0:F1} MB");
});

T("U2", "Escrita em lote: 1.000 recibos com lote de 100 geram 11 flushes, não 1.000", async () =>
{
    using var ms = new MemoryStream();
    var flushes = await EscritorRecibos.EscreverAsync(ms, Enumerable.Range(1, 1000).Select(i => $"recibo;{i}"), 100, CancellationToken.None);
    Igual(11, flushes);
    Igual(1000, Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, "linhas gravadas");
});

// ───────────────────────── Unidade 4 ─────────────────────────
T("U4", "SemaphoreSlim: teto de 3 respeitado e nenhum slot perdido com 50% de exceções", async () =>
{
    using var lim = new LimitadorConcorrencia(3);
    var tarefas = Enumerable.Range(0, 60).Select(i => Task.Run(async () =>
    {
        try { await lim.ExecutarAsync<int>(async ct => { await Task.Delay(5, ct); if (i % 2 == 0) throw new InvalidOperationException("falha"); return i; }, CancellationToken.None); }
        catch (InvalidOperationException) { }
    }));
    await Task.WhenAll(tarefas);
    Igual(3, lim.Pico, "pico de concorrência");
    // se algum slot tivesse vazado, três execuções simultâneas não caberiam
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    var bloqueio = new TaskCompletionSource();
    var tres = Enumerable.Range(0, 3).Select(_ => lim.ExecutarAsync(async ct => { await bloqueio.Task.WaitAsync(ct); return 0; }, cts.Token)).ToArray();
    await Task.Delay(50);
    Verdadeiro(tres.All(t => !t.IsFaulted), "as três aquisições entraram");
    bloqueio.SetResult();
    await Task.WhenAll(tres);
});

S("U4", "Fila Wait cheia: TryWrite falha e a rejeição é contada (vira HTTP 429)", () =>
{
    var f = new FilaPedidos(new OpcoesFila(Capacidade: 5, ModoCheia: BoundedChannelFullMode.Wait, Consumidores: 0));
    for (var i = 0; i < 5; i++) Verdadeiro(f.TentarEnfileirar(PedidoId.Novo()), $"item {i} aceito");
    Verdadeiro(!f.TentarEnfileirar(PedidoId.Novo()), "sexto item rejeitado");
    Igual(5L, f.Metricas.Valor("aceitos")); Igual(1L, f.Metricas.Valor("rejeitados")); Igual(5, f.Profundidade);
});

S("U4", "Fila DropOldest: descarte é contado separado de rejeição", () =>
{
    var f = new FilaPedidos(new OpcoesFila(Capacidade: 5, ModoCheia: BoundedChannelFullMode.DropOldest, Consumidores: 0));
    for (var i = 0; i < 8; i++) f.TentarEnfileirar(PedidoId.Novo());
    Igual(3L, f.Metricas.Valor("descartados")); Igual(0L, f.Metricas.Valor("rejeitados")); Igual(5, f.Profundidade);
});

T("U4", "Backpressure: produtor espera vaga e respeita cancelamento", async () =>
{
    var f = new FilaPedidos(new OpcoesFila(Capacidade: 1, Consumidores: 0));
    await f.EnfileirarAsync(PedidoId.Novo(), CancellationToken.None);
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    var sw = Stopwatch.StartNew();
    await LancaAsync<OperationCanceledException>(async () => await f.EnfileirarAsync(PedidoId.Novo(), cts.Token));
    Verdadeiro(sw.ElapsedMilliseconds >= 90, $"produtor deveria esperar ~100 ms (esperou {sw.ElapsedMilliseconds})");
});

T("U4", "Worker: parada conclui a fila e drena os itens já aceitos; duplicado é ignorado", async () =>
{
    var opcoes = new OpcoesFila(Capacidade: 50, Consumidores: 2);
    var lim = new LimitadorConcorrencia(2);
    var repo = new RepositorioPedidosEmMemoria(TimeSpan.FromMilliseconds(3), lim);
    var sc = new ServiceCollection()
        .AddSingleton<IRepositorioPedidos>(repo).AddSingleton<INotificadorPedidos, NotificadorNulo>().AddSingleton(TimeProvider.System);
    await using var sp = sc.BuildServiceProvider();
    var fila = new FilaPedidos(opcoes);
    var w = new TrabalhadorFila(fila, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<TrabalhadorFila>.Instance);
    var ids = new List<PedidoId>();
    for (var i = 0; i < 30; i++) { var p = Novo(cliente: i == 7 ? "FALHA-teste" : $"c{i}"); await repo.AdicionarAsync(p, default); ids.Add(p.Id); }
    await w.StartAsync(default);
    foreach (var id in ids) await fila.EnfileirarAsync(id, default);
    await fila.EnfileirarAsync(ids[0], default); // reentrega do mesmo pedido
    await w.StopAsync(default);
    Verdadeiro(!fila.TentarEnfileirar(PedidoId.Novo()), "após a parada a fila não aceita novos itens");
    Igual(29L, fila.Metricas.Valor("processados"), "processados (30 menos 1 falha simulada)");
    Igual(1L, fila.Metricas.Valor("falhas"), "falha isolada não derruba consumidor");
    Igual(1, w.Duplicados, "duplicados ignorados");
    Igual(0, fila.Profundidade, "fila drenada");
    Verdadeiro(lim.Pico <= 2, $"pico no banco {lim.Pico} <= 2");
});

// ───────────────────────── Unidade 6 ─────────────────────────
T("U6", "IoC: grafo valida no build (ValidateOnBuild) e scoped não é resolvido da raiz", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using (var escopo = f.App.Services.CreateScope()) escopo.ServiceProvider.GetRequiredService<ServicoPedidos>();
    Lanca<InvalidOperationException>(() => f.App.Services.GetRequiredService<ServicoPedidos>());
    Igual(typeof(NotificadorSignalR), f.App.Services.GetRequiredService<INotificadorPedidos>().GetType(), "módulo de notificações");
});

S("U6", "ValidateOnBuild detecta dependência cativa (singleton que recebe scoped)", () =>
{
    var sc = new ServiceCollection();
    sc.AddScoped<ServicoPedidos>(_ => null!);
    sc.AddSingleton<ConsumidorCativo>();
    var ex = Lanca<AggregateException>(() => sc.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
    Verdadeiro(ex.InnerExceptions[0].Message.Contains("scoped", StringComparison.OrdinalIgnoreCase), ex.InnerExceptions[0].Message);
});

S("U6", "Arquitetura: Domain não referencia projetos; Application só referencia Domain", () =>
{
    string[] Refs(Assembly a) => [.. a.GetReferencedAssemblies().Select(n => n.Name!).Where(n => n.StartsWith("HubPedidos", StringComparison.Ordinal)).Order()];
    Igual("", string.Join(",", Refs(typeof(Pedido).Assembly)), "Domain");
    Igual("HubPedidos.Domain", string.Join(",", Refs(typeof(ServicoPedidos).Assembly)), "Application");
    Verdadeiro(!typeof(CriarPedidoRequest).Assembly.GetReferencedAssemblies().Any(n => n.Name!.Contains("AspNetCore", StringComparison.Ordinal)),
        "DTOs da Application não dependem de ASP.NET Core");
});

T("U6", "Compatibilidade: cliente v1 congelado continua funcional com v2 publicada", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var c = f.Cliente("cliente:ana");
    var criado = await (await c.PostAsJsonAsync("/api/pedidos", Req())).Content.ReadFromJsonAsync<JsonElement>();
    var id = criado.GetProperty("id").GetString();
    var v1 = await c.GetFromJsonAsync<ClienteV1.Pedido>($"/api/v1/pedidos/{id}");
    Igual(100m, v1!.Total, "v1: total numérico"); Igual(1, v1.QuantidadeItens, "v1: quantidade");
    var semCabecalho = await c.GetFromJsonAsync<ClienteV1.Pedido>($"/api/pedidos/{id}");
    Igual(100m, semCabecalho!.Total, "sem api-version => v1 (padrão)");
    var r = await c.GetAsync($"/api/v1/pedidos/{id}");
    Verdadeiro(r.Headers.Contains("Deprecation") && r.Headers.Contains("Sunset"), "cabeçalhos de ciclo de vida na v1");
});

T("U6", "v2: mudança incompatível documentada (total vira objeto e itens são expostos)", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var c = f.Cliente("cliente:ana");
    var id = (await (await c.PostAsJsonAsync("/api/pedidos", Req())).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
    var req = new HttpRequestMessage(HttpMethod.Get, $"/api/pedidos/{id}");
    req.Headers.Add("api-version", "2");
    var v2 = await (await c.SendAsync(req)).Content.ReadFromJsonAsync<JsonElement>();
    Igual(JsonValueKind.Object, v2.GetProperty("total").ValueKind, "total na v2");
    Igual("BRL", v2.GetProperty("total").GetProperty("moeda").GetString());
    Igual(1, v2.GetProperty("itens").GetArrayLength());
});

T("U6", "Versão não suportada responde 400 com as versões aceitas", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var c = f.Cliente("cliente:ana");
    var req = new HttpRequestMessage(HttpMethod.Get, $"/api/pedidos/{PedidoId.Novo()}");
    req.Headers.Add("api-version", "3");
    var r = await c.SendAsync(req);
    Igual(HttpStatusCode.BadRequest, r.StatusCode);
    Verdadeiro((await r.Content.ReadAsStringAsync()).Contains("Use: 1, 2", StringComparison.Ordinal), "mensagem lista versões");
});

// ───────────────────────── Unidade 7 ─────────────────────────
T("U7", "ETag: estável, 304 com If-None-Match, 200 com valor inválido e nova ETag após mudança", async () =>
{
    await using var f = await FabricaHub.CriarAsync(new Dictionary<string, string> { ["Fila:Consumidores"] = "0" });
    using var c = f.Cliente("cliente:ana");
    var id = (await (await c.PostAsJsonAsync("/api/pedidos", Req())).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    var r1 = await c.GetAsync($"/api/v2/pedidos/{id}");
    var r2 = await c.GetAsync($"/api/v2/pedidos/{id}");
    var etag = r1.Headers.ETag!.Tag;
    Igual(etag, r2.Headers.ETag!.Tag, "estabilidade");
    var cond = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/pedidos/{id}"); cond.Headers.TryAddWithoutValidation("If-None-Match", etag);
    var r304 = await c.SendAsync(cond);
    Igual(HttpStatusCode.NotModified, r304.StatusCode); Igual(0, (await r304.Content.ReadAsByteArrayAsync()).Length, "corpo do 304");
    var lixo = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/pedidos/{id}"); lixo.Headers.TryAddWithoutValidation("If-None-Match", "sem-aspas");
    Igual(HttpStatusCode.OK, (await c.SendAsync(lixo)).StatusCode, "valor inválido");
    var v1 = await c.GetAsync($"/api/v1/pedidos/{id}");
    Verdadeiro(v1.Headers.ETag!.Tag != etag, "v1 e v2 têm representações e ETags diferentes");
    // muda o estado do pedido (como o worker faria) e confere que a ETag antiga ficou obsoleta
    var pedido = await f.App.Services.GetRequiredService<IRepositorioPedidos>().ObterAsync(PedidoId.Parse(id, null), default);
    pedido!.AlterarStatus(StatusPedido.Processado, DateTimeOffset.UtcNow);
    var velho = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/pedidos/{id}"); velho.Headers.TryAddWithoutValidation("If-None-Match", etag);
    var r3 = await c.SendAsync(velho);
    Igual(HttpStatusCode.OK, r3.StatusCode, "ETag obsoleta");
    Verdadeiro(r3.Headers.ETag!.Tag != etag, "nova ETag após mudança");
});

T("U7", "Output cache: acerto na leitura pública, variação por query, invalidação por tag e exclusão de autenticados", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var anon = f.Cliente();
    using var ana = f.Cliente("cliente:ana");
    async Task<string> Gerado(HttpClient c, string q = "") => (await c.GetFromJsonAsync<JsonElement>("/api/estatisticas" + q)).GetProperty("geradoEm").GetString()!;
    var a = await Gerado(anon); var b = await Gerado(anon);
    Igual(a, b, "segunda leitura anônima servida do cache");
    Verdadeiro(await Gerado(anon, "?regiao=Sul") != a, "query regiao gera outra entrada");
    Verdadeiro(await Gerado(ana) != a, "requisição com Authorization não é servida do cache compartilhado");
    await ana.PostAsJsonAsync("/api/pedidos", Req());
    Verdadeiro(await Gerado(anon) != a, "POST invalidou a tag 'pedidos'");
});

T("U7", "Autorização: anônimo 401, outro cliente não enxerga (404) nem cria em nome alheio (403)", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var ana = f.Cliente("cliente:ana");
    using var bia = f.Cliente("cliente:bia");
    using var anon = f.Cliente();
    var id = (await (await ana.PostAsJsonAsync("/api/pedidos", Req())).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
    Igual(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/v2/pedidos/{id}")).StatusCode, "anônimo");
    Igual(HttpStatusCode.NotFound, (await bia.GetAsync($"/api/v2/pedidos/{id}")).StatusCode, "outro cliente");
    Igual(HttpStatusCode.Forbidden, (await bia.PostAsJsonAsync("/api/pedidos", Req(cliente: "ana"))).StatusCode, "criar em nome de outro");
    using var admin = f.Cliente("admin");
    Igual(HttpStatusCode.OK, (await admin.GetAsync($"/api/v2/pedidos/{id}")).StatusCode, "admin enxerga");
});

// ───────────────────────── Unidade 8 ─────────────────────────
T("U8", "Ambiente Testing recusa banco de desenvolvimento", async () =>
{
    var ex = await LancaAsync<InvalidOperationException>(() => FabricaHub.CriarAsync(new Dictionary<string, string> { ["Banco:Nome"] = "hub_dev" }));
    Verdadeiro(ex.Message.Contains("efemero", StringComparison.Ordinal), ex.Message);
});

T("U8", "Criação 201 com Location e consulta pelo endereço devolvido", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var c = f.Cliente("cliente:ana");
    var r = await c.PostAsJsonAsync("/api/pedidos", Req(prioridade: "Alta"));
    Igual(HttpStatusCode.Created, r.StatusCode);
    var corpo = await r.Content.ReadFromJsonAsync<JsonElement>();
    Igual("Prioritario", corpo.GetProperty("categoria").GetString());
    Igual(HttpStatusCode.OK, (await c.GetAsync(r.Headers.Location)).StatusCode, "GET no Location");
});

T("U8", "Validação: 400 com ProblemDetails para DTO inválido e para regra de domínio", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var c = f.Cliente("cliente:ana");
    var r1 = await c.PostAsJsonAsync("/api/pedidos", Req(qtd: 0));
    Igual(HttpStatusCode.BadRequest, r1.StatusCode, "quantidade 0");
    Verdadeiro(r1.Content.Headers.ContentType!.MediaType == "application/problem+json", "problem+json");
    var r2 = await c.PostAsJsonAsync("/api/pedidos", new CriarPedidoRequest("ana", "Sul", "Normal", [new ItemRequest(new string('S', 30), 1, 1m)]));
    Igual(HttpStatusCode.BadRequest, r2.StatusCode, "SKU longo (DomainException)");
});

T("U8", "Fila cheia na API: terceiro pedido recebe 429 e não é gravado", async () =>
{
    await using var f = await FabricaHub.CriarAsync(new Dictionary<string, string> { ["Fila:Capacidade"] = "2", ["Fila:Consumidores"] = "0" });
    using var c = f.Cliente("cliente:ana");
    var codigos = new List<HttpStatusCode>();
    for (var i = 0; i < 3; i++) codigos.Add((await c.PostAsJsonAsync("/api/pedidos", Req())).StatusCode);
    Igual("Created,Created,429", string.Join(",", codigos.Select(s => s == (HttpStatusCode)429 ? "429" : s.ToString())));
    Igual(2, await f.App.Services.GetRequiredService<IRepositorioPedidos>().ContarAsync(default), "pedido rejeitado não é gravado");
});

T("U8", "Fluxo assíncrono: pedido sai de Recebido para Processado pelo consumidor", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var c = f.Cliente("cliente:ana");
    var id = (await (await c.PostAsJsonAsync("/api/pedidos", Req())).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
    await Eventualmente(async () => (await c.GetFromJsonAsync<JsonElement>($"/api/v2/pedidos/{id}")).GetProperty("status").GetString() == "Processado",
        "pedido deveria ser processado");
    var v = (await c.GetFromJsonAsync<JsonElement>($"/api/v2/pedidos/{id}")).GetProperty("versao").GetInt32();
    Igual(2, v, "versão incrementada");
});

T("U8", "Importação de lote: só admin; leitura incremental do corpo", async () =>
{
    await using var f = await FabricaHub.CriarAsync();
    using var cli = f.Cliente("cliente:ana");
    using var adm = f.Cliente("admin");
    var corpo = "ana;Sul;Normal;A:1:10\nbia;Norte;Alta;B:2:5|C:1:1\ncaio;Sudeste;Normal;D:1:7000\n";
    Igual(HttpStatusCode.Forbidden, (await cli.PostAsync("/api/pedidos/lote", new StringContent(corpo))).StatusCode, "cliente");
    var r = await adm.PostAsync("/api/pedidos/lote", new StringContent(corpo));
    Igual(3, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("importados").GetInt32());
});

// ───────────────────────── Execução ─────────────────────────
var selecionados = casos.Where(c => filtro is null || c.Unidade == filtro).ToList();
Console.WriteLine($"HubPedidos.Tests | {RuntimeInfo()} | casos={selecionados.Count} repetições={repeticoes} semente={semente}");
int ok = 0, falhas = 0;
var tempos = new Dictionary<string, double>();
for (var rep = 1; rep <= repeticoes; rep++)
{
    var rnd = new Random(semente + rep);
    var ordem = selecionados.OrderBy(_ => rnd.Next()).ToList(); // ordem aleatória reprodutível pela semente
    foreach (var caso in ordem)
    {
        var sw = Stopwatch.StartNew();
        try { await caso.Corpo(); ok++; if (repeticoes == 1) Console.WriteLine($"  [OK]    {caso.Unidade}  {caso.Nome}  ({sw.Elapsed.TotalMilliseconds:F0} ms)"); }
#pragma warning disable CA1031 // o executor registra qualquer falha de teste e segue para o próximo caso
        catch (Exception ex) { falhas++; Console.WriteLine($"  [FALHA] {caso.Unidade}  {caso.Nome}\n          {ex.GetType().Name}: {ex.Message}"); }
#pragma warning restore CA1031
    }
    if (repeticoes > 1) Console.WriteLine($"  rodada {rep,2}: acumulado {ok} ok, {falhas} falha(s)");
}
foreach (var g in selecionados.GroupBy(c => c.Unidade)) Console.Write($"{g.Key}={g.Count()} ");
Console.WriteLine();
Console.WriteLine($"Resultado: {ok} aprovados, {falhas} falha(s).");
return falhas == 0 ? 0 : 1;

static string RuntimeInfo() => $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription.Split('#')[0].Trim()}";

namespace HubPedidos.Tests
{
    /// <summary>Fixture que representa o front-end legado: conhece apenas o contrato v1.</summary>
    public static class ClienteV1
    {
        public sealed record Pedido(string Id, string Cliente, string Status, decimal Total, int QuantidadeItens, string Categoria);
    }

    public sealed class ConsumidorCativo(ServicoPedidos servico) { public ServicoPedidos Servico { get; } = servico; }

    /// <summary>Stream que gera linhas sob demanda: o conteúdo total nunca existe inteiro em memória.</summary>
    public sealed class FluxoGeradoStream(int linhas) : Stream
    {
        private int _proxima;
        private byte[] _atual = [];
        private int _pos;
        public long BytesEntregues { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos == _atual.Length)
            {
                if (_proxima == linhas) return 0;
                _atual = Encoding.UTF8.GetBytes($"cliente{_proxima};Nordeste;Normal;SKU{_proxima % 97}:3:19.90|AÇÚCAR:1:4.99\n");
                _pos = 0; _proxima++;
            }
            var n = Math.Min(count, _atual.Length - _pos);
            Array.Copy(_atual, _pos, buffer, offset, n);
            _pos += n; BytesEntregues += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesEntregues; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static class CultureInfoHelper
    {
        public static string F(FormattableString s) => s.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

namespace HubPedidos.Tests.Ruins.Duplicado
{
    [ProcessadorPedido(CategoriaProcessamento.Padrao, 1)] public sealed class A : IProcessadorPedido { public CategoriaProcessamento Categoria => CategoriaProcessamento.Padrao; public string Processar(Pedido pedido) => "a"; }
    [ProcessadorPedido(CategoriaProcessamento.Padrao, 2)] public sealed class B : IProcessadorPedido { public CategoriaProcessamento Categoria => CategoriaProcessamento.Padrao; public string Processar(Pedido pedido) => "b"; }
}
namespace HubPedidos.Tests.Ruins.SemAtributo
{
    public sealed class C : IProcessadorPedido { public CategoriaProcessamento Categoria => CategoriaProcessamento.Padrao; public string Processar(Pedido pedido) => "c"; }
}
namespace HubPedidos.Tests.Ruins.Divergente
{
    [ProcessadorPedido(CategoriaProcessamento.Remoto, 1)] public sealed class D : IProcessadorPedido { public CategoriaProcessamento Categoria => CategoriaProcessamento.Padrao; public string Processar(Pedido pedido) => "d"; }
}
namespace HubPedidos.Tests.Ruins.SemConstrutor
{
    [ProcessadorPedido(CategoriaProcessamento.Padrao, 1)] public sealed class E(int x) : IProcessadorPedido { public CategoriaProcessamento Categoria => CategoriaProcessamento.Padrao; public string Processar(Pedido pedido) => x.ToString(System.Globalization.CultureInfo.InvariantCulture); }
}
