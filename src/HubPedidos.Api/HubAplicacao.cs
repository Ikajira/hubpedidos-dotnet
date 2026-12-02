using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using HubPedidos.Application;
using HubPedidos.Application.Contratos;
using HubPedidos.Application.Fila;
using HubPedidos.Application.Importacao;
using HubPedidos.Domain;
using HubPedidos.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Net.Http.Headers;

namespace HubPedidos.Api;

/// <summary>Composition root. Os testes chamam Criar() com sobrescritas de serviços (fábrica de testes).</summary>
public static class HubAplicacao
{
    public static readonly string[] VersoesSuportadas = ["1", "2"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static WebApplication Criar(string[] args, Action<WebApplicationBuilder>? configurar = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
        builder.Services.AddModuloPedidos(builder.Configuration).AddModuloProcessamento(builder.Configuration).AddModuloNotificacoes();
        builder.Services.AddAuthentication(TokenDidaticoHandler.Esquema).AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TokenDidaticoHandler>(TokenDidaticoHandler.Esquema, null);
        builder.Services.AddAuthorization();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<TradutorExcecoes>();
        builder.Services.AddOutputCache(o =>
        {
            o.AddPolicy("publico", p => p.Expire(TimeSpan.FromSeconds(30)).Tag("pedidos").SetVaryByQuery("regiao"));
        });
        configurar?.Invoke(builder);
        // Proteção: em ambiente de teste, só o banco efêmero é aceito (evita apagar dados de desenvolvimento).
        if (builder.Environment.IsEnvironment("Testing") && builder.Configuration["Banco:Nome"] != "efemero")
            throw new InvalidOperationException($"Ambiente Testing exige Banco:Nome=efemero (recebido '{builder.Configuration["Banco:Nome"]}').");
        var app = builder.Build();

        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseOutputCache(); // depois de autenticação/autorização
        app.Use(async (ctx, next) =>
        {   // nomeia o span HTTP pela rota (ex.: "POST /api/pedidos") para a análise de trace
            await next(ctx);
            if (System.Diagnostics.Activity.Current is { } a && ctx.GetEndpoint() is RouteEndpoint e)
                a.DisplayName = $"{ctx.Request.Method} {e.RoutePattern.RawText}";
        });
        app.MapHub<PedidosHub>("/hubs/pedidos");
        MapearPedidos(app);
        return app;
    }

    private static void MapearPedidos(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/pedidos", async (CriarPedidoRequest req, ServicoPedidos servico, FilaPedidos fila, IOutputCacheStore cache, HttpContext ctx, CancellationToken ct) =>
        {
            var erros = MapeadorPedidos.Validar(req);
            if (erros.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["pedido"] = [.. erros] });
            if (!Autorizacao.PodeVer(ctx.User, req.Cliente)) return Results.Forbid();
            // Admissão antes da escrita: com a fila cheia, rejeita sem gastar conexão do banco
            // e sem deixar pedido gravado que nunca será processado.
            if (fila.Opcoes.ModoCheia == BoundedChannelFullMode.Wait && fila.Profundidade >= fila.Opcoes.Capacidade)
            {
                fila.Metricas.Incrementar("rejeitados");
                ctx.Response.Headers.RetryAfter = "1";
                return Results.Problem("Fila de processamento cheia. Tente novamente em instantes.", statusCode: 429);
            }
            var r = await servico.CriarAsync(req, ct);
            await cache.EvictByTagAsync("pedidos", ct); // invalida leituras públicas em cache
            if (!fila.TentarEnfileirar(r.Pedido.Id))
            {   // corrida rara: a vaga acabou entre a checagem e a gravação; espera curta (backpressure)
                using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
                prazo.CancelAfter(TimeSpan.FromSeconds(2));
                try { await fila.EnfileirarAsync(r.Pedido.Id, prazo.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Results.Problem("Pedido registrado, processamento adiado.", statusCode: 503);
                }
            }
            return Results.Created($"/api/v2/pedidos/{r.Pedido.Id}", new { id = r.Pedido.Id.ToString(), categoria = r.Categoria.ToString(), r.Encaminhamento });
        }).RequireAuthorization();

        // Versão na rota: v1 congelada (cliente legado) e v2 com mudança incompatível documentada.
        api.MapGet("/v1/pedidos/{id}", async (string id, HttpContext ctx, ServicoPedidos s, CancellationToken ct) =>
        {
            ctx.Response.Headers["Deprecation"] = "@1798761600";            // RFC 9745: depreciada em 01/01/2027
            ctx.Response.Headers["Sunset"] = "Thu, 01 Jul 2027 00:00:00 GMT"; // RFC 8594: remoção prevista
            ctx.Response.Headers.Link = "</api/v2/pedidos/" + id + ">; rel=\"successor-version\"";
            return await ResponderAsync(ctx, s, id, MapeadorPedidos.ParaV1, ct);
        }).RequireAuthorization();
        api.MapGet("/v2/pedidos/{id}", (string id, HttpContext ctx, ServicoPedidos s, CancellationToken ct) => ResponderAsync(ctx, s, id, MapeadorPedidos.ParaV2, ct)).RequireAuthorization();

        // Versão por cabeçalho: ausente => v1 (padrão), não suportada => 400 com versões aceitas.
        api.MapGet("/pedidos/{id}", (string id, HttpContext ctx, ServicoPedidos s, CancellationToken ct) =>
        {
            var v = ctx.Request.Headers["api-version"].ToString();
            return v switch
            {
                "" or "1" => ResponderAsync(ctx, s, id, MapeadorPedidos.ParaV1, ct),
                "2" => ResponderAsync(ctx, s, id, MapeadorPedidos.ParaV2, ct),
                _ => Task.FromResult(Results.Problem($"Versão '{v}' não suportada. Use: {string.Join(", ", VersoesSuportadas)}.", statusCode: 400))
            };
        }).RequireAuthorization();

        // Leitura pública e idempotente: pode ir para o output cache (não depende do usuário).
        api.MapGet("/estatisticas", async (IRepositorioPedidos repo, string? regiao, CancellationToken ct) =>
        {
            var lista = await repo.ListarAsync(1, 10_000, ct);
            var filtrada = regiao is null ? lista : lista.Where(p => p.Regiao.ToString().Equals(regiao, StringComparison.OrdinalIgnoreCase)).ToList();
            return Results.Ok(new { total = filtrada.Count, valor = filtrada.Sum(p => p.Total), geradoEm = DateTimeOffset.UtcNow });
        }).CacheOutput("publico");

        // Importação de lote (unidade 2): leitura incremental do corpo, sem carregar tudo em memória.
        api.MapPost("/pedidos/lote", async (HttpRequest req, ServicoPedidos s, CancellationToken ct) =>
        {
            var importador = new ImportadorIncremental(limiteBytes: 5 * 1024 * 1024);
            int ok = 0;
            await foreach (var item in importador.LerAsync(req.Body, ct)) { await s.CriarAsync(item, ct); ok++; }
            return Results.Ok(new { importados = ok });
        }).RequireAuthorization(p => p.RequireRole("admin"));

        api.MapGet("/metricas/fila", (FilaPedidos f, TrabalhadorFila t) => Results.Ok(new { profundidade = f.Profundidade, contadores = f.Metricas.Instantaneo(), duplicados = t.Duplicados }));
    }

    /// <summary>ETag forte calculada sobre a representação serializada da versão pedida; 304 quando não mudou.</summary>
    private static async Task<IResult> ResponderAsync<T>(HttpContext ctx, ServicoPedidos s, string id, Func<Pedido, T> mapear, CancellationToken ct)
    {
        if (!PedidoId.TryParse(id, null, out var pid)) return Results.Problem("Identificador inválido.", statusCode: 400);
        var pedido = await s.ObterAsync(pid, ct);
        if (pedido is null) return Results.NotFound();
        if (!Autorizacao.PodeVer(ctx.User, pedido.Cliente)) return Results.NotFound(); // não revela a existência
        var corpo = JsonSerializer.SerializeToUtf8Bytes(mapear(pedido), Json);
        var etag = new EntityTagHeaderValue("\"" + Convert.ToHexString(SHA256.HashData(corpo))[..16] + "\"");
        ctx.Response.Headers.ETag = etag.ToString();
        ctx.Response.Headers.CacheControl = "private, no-cache"; // resposta personalizada: nunca em cache compartilhado
        if (EntityTagHeaderValue.TryParseList(ctx.Request.Headers.IfNoneMatch.Where(x => x is not null).Select(x => x!).ToList(), out var recebidas) && recebidas.Any(e => e.Compare(etag, useStrongComparison: true)))
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Bytes(corpo, "application/json");
    }
}
