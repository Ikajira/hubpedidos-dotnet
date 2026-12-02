using System.Diagnostics;
using System.Net.Http.Headers;
using HubPedidos.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HubPedidos.Tests;

/// <summary>
/// Fábrica de testes customizada: sobe a aplicação real (mesmo composition root de produção) em Kestrel
/// numa porta dinâmica de loopback, com ambiente "Testing", banco efêmero em memória e serviços substituíveis.
/// Equivale ao papel de WebApplicationFactory&lt;Program&gt; com WithWebHostBuilder.
/// </summary>
public sealed class FabricaHub : IAsyncDisposable
{
    public WebApplication App { get; }
    public Uri Base { get; }

    private FabricaHub(WebApplication app, Uri b) => (App, Base) = (app, b);

    public static async Task<FabricaHub> CriarAsync(IDictionary<string, string>? config = null, Action<IServiceCollection>? servicos = null)
    {
        var args = new List<string> { "--environment=Testing", "--Banco:Nome=efemero", "--Banco:LatenciaMs=0", "--urls=http://127.0.0.1:0" };
        if (config is not null) args.AddRange(config.Select(kv => $"--{kv.Key}={kv.Value}"));
        var app = HubAplicacao.Criar([.. args], b =>
        {
            b.Logging.ClearProviders(); // saída de teste limpa; falhas aparecem pelas asserções
            if (servicos is not null) servicos(b.Services);
        });
        await app.StartAsync();
        var endereco = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new FabricaHub(app, new Uri(endereco));
    }

    /// <summary>Cliente sem redirecionamento automático e com token explícito (ou anônimo).</summary>
    public HttpClient Cliente(string? token = null)
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = Base, Timeout = TimeSpan.FromSeconds(10) };
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

public sealed class FalhaTesteException(string m) : Exception(m);

public static class Afirmar
{
    public static void Igual<T>(T esperado, T obtido, string? ctx = null)
    {
        if (!EqualityComparer<T>.Default.Equals(esperado, obtido))
            throw new FalhaTesteException($"{ctx}{(ctx is null ? "" : ": ")}esperado <{esperado}>, obtido <{obtido}>");
    }
    public static void Verdadeiro(bool c, string msg) { if (!c) throw new FalhaTesteException(msg); }
    public static async Task<TEx> LancaAsync<TEx>(Func<Task> f) where TEx : Exception
    {
        try { await f(); }
        catch (TEx ex) { return ex; }
        catch (Exception ex) { throw new FalhaTesteException($"esperada {typeof(TEx).Name}, lançada {ex.GetType().Name}: {ex.Message}"); }
        throw new FalhaTesteException($"esperada {typeof(TEx).Name}, nada foi lançado");
    }
    public static TEx Lanca<TEx>(Action f) where TEx : Exception
    {
        try { f(); }
        catch (TEx ex) { return ex; }
        catch (Exception ex) { throw new FalhaTesteException($"esperada {typeof(TEx).Name}, lançada {ex.GetType().Name}: {ex.Message}"); }
        throw new FalhaTesteException($"esperada {typeof(TEx).Name}, nada foi lançado");
    }

    /// <summary>Espera por condição com prazo curto e polling, em vez de atraso fixo arbitrário.</summary>
    public static async Task Eventualmente(Func<Task<bool>> cond, string msg, int prazoMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < prazoMs) { if (await cond()) return; await Task.Delay(10); }
        throw new FalhaTesteException($"{msg} (prazo de {prazoMs} ms esgotado)");
    }
}

public sealed record CasoTeste(string Unidade, string Nome, Func<Task> Corpo);
