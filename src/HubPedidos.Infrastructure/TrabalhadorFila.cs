using System.Collections.Concurrent;
using System.Diagnostics;
using HubPedidos.Application;
using HubPedidos.Application.Fila;
using HubPedidos.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HubPedidos.Infrastructure;

/// <summary>
/// Consumidores da fila. Cada item recebe um escopo de DI próprio. Falha em um item é registrada
/// e não derruba os demais consumidores. No encerramento, a fila é concluída e os pendentes são drenados.
/// </summary>
public sealed partial class TrabalhadorFila(FilaPedidos fila, IServiceScopeFactory escopos, ILogger<TrabalhadorFila> log) : BackgroundService
{
    private readonly ConcurrentDictionary<PedidoId, byte> _processados = new();
    public int Duplicados => _duplicados;
    private int _duplicados;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumidores = Enumerable.Range(1, fila.Opcoes.Consumidores).Select(n => ConsumirAsync(n, stoppingToken));
        return Task.WhenAll(consumidores);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        fila.Concluir(); // política: parar de aceitar e drenar o que já foi aceito
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // No .NET 10 o ExecuteAsync roda em Task.Run; se a parada chegar antes de ele começar,
        // os consumidores nunca executam. A drenagem final garante que nada aceito fique para trás.
        while (fila.Leitor.TryRead(out var pendente)) await ProcessarAsync(0, pendente, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ConsumirAsync(int numero, CancellationToken parada)
    {
        // Lê até a fila ser concluída; o token de parada interrompe a espera por novos itens.
        try
        {
            await foreach (var job in fila.Leitor.ReadAllAsync(parada).ConfigureAwait(false))
                await ProcessarAsync(numero, job, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (parada.IsCancellationRequested)
        {
            while (fila.Leitor.TryRead(out var pendente)) await ProcessarAsync(numero, pendente, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ProcessarAsync(int consumidor, ProcessarPedidoJob job, CancellationToken ct)
    {
        fila.Metricas.RegistrarEspera(Stopwatch.GetElapsedTime(job.EnfileiradoEmTicks).TotalMilliseconds);
        var inicio = Stopwatch.GetTimestamp();
        using var atividade = Telemetria.Fonte.StartActivity("fila.processar");
        atividade?.SetTag("pedido.id", job.PedidoId.ToString());
        try
        {
            if (!_processados.TryAdd(job.PedidoId, 0)) { Interlocked.Increment(ref _duplicados); return; }
            using var escopo = escopos.CreateScope();
            var repo = escopo.ServiceProvider.GetRequiredService<IRepositorioPedidos>();
            var notificador = escopo.ServiceProvider.GetRequiredService<INotificadorPedidos>();
            var tempo = escopo.ServiceProvider.GetRequiredService<TimeProvider>();
            var pedido = await repo.ObterAsync(job.PedidoId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Pedido {job.PedidoId} não encontrado.");
            if (pedido.Cliente.Contains("FALHA", StringComparison.Ordinal)) throw new InvalidOperationException("Falha simulada no processamento.");
            pedido.AlterarStatus(StatusPedido.Processado, tempo.GetUtcNow());
            await repo.SalvarStatusAsync(pedido, ct).ConfigureAwait(false);
            await notificador.PedidoAtualizadoAsync(pedido, ct).ConfigureAwait(false);
            fila.Metricas.Incrementar("processados");
            if (log.IsEnabled(LogLevel.Debug))
            {
                var ms = Stopwatch.GetElapsedTime(inicio).TotalMilliseconds;
                LogSucesso(log, job.PedidoId, consumidor, ms);
            }
        }
#pragma warning disable CA1031 // falha de um item não pode encerrar o consumidor
        catch (Exception ex)
#pragma warning restore CA1031
        {
            fila.Metricas.Incrementar("falhas");
            LogFalha(log, ex, job.PedidoId, consumidor);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Pedido {PedidoId} processado pelo consumidor {Consumidor} em {Ms:F1} ms")]
    private static partial void LogSucesso(ILogger l, PedidoId pedidoId, int consumidor, double ms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Falha ao processar {PedidoId} no consumidor {Consumidor}")]
    private static partial void LogFalha(ILogger l, Exception ex, PedidoId pedidoId, int consumidor);
}
