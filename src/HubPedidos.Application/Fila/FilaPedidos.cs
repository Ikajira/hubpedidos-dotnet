using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using HubPedidos.Domain;

namespace HubPedidos.Application.Fila;

/// <summary>Job imutável com dados mínimos: nada de DbContext ou entidade rastreada dentro do item.</summary>
public sealed record ProcessarPedidoJob(PedidoId PedidoId, long EnfileiradoEmTicks);

public sealed record OpcoesFila(int Capacidade = 100, BoundedChannelFullMode ModoCheia = BoundedChannelFullMode.Wait, int Consumidores = 4, int LimiteBanco = 2);

/// <summary>Contadores atômicos expostos para observação (fila, aceitos, rejeitados, descartados, processados, falhas).</summary>
public sealed class MetricasFila
{
    private readonly ConcurrentDictionary<string, long> _c = new();
    private readonly ConcurrentQueue<double> _esperasMs = new();
    public long Incrementar(string nome) => _c.AddOrUpdate(nome, 1, (_, v) => v + 1);
    public long Valor(string nome) => _c.GetValueOrDefault(nome);
    public void RegistrarEspera(double ms) => _esperasMs.Enqueue(ms);
    public IReadOnlyCollection<double> Esperas => _esperasMs;
    public IReadOnlyDictionary<string, long> Instantaneo() => _c.ToDictionary(k => k.Key, v => v.Value);
}

public sealed class FilaPedidos
{
    private readonly Channel<ProcessarPedidoJob> _canal;
    public OpcoesFila Opcoes { get; }
    public MetricasFila Metricas { get; } = new();
    public ChannelReader<ProcessarPedidoJob> Leitor => _canal.Reader;
    public int Profundidade => _canal.Reader.Count;

    public FilaPedidos(OpcoesFila opcoes)
    {
        Opcoes = opcoes;
        _canal = Channel.CreateBounded<ProcessarPedidoJob>(
            new BoundedChannelOptions(opcoes.Capacidade) { FullMode = opcoes.ModoCheia, SingleReader = false, SingleWriter = false },
            itemDropped: _ => Metricas.Incrementar("descartados"));
    }

    /// <summary>Modo com espera: o produtor aguarda vaga (backpressure) ou desiste no cancelamento.</summary>
    public async ValueTask EnfileirarAsync(PedidoId id, CancellationToken ct)
    {
        await _canal.Writer.WriteAsync(new ProcessarPedidoJob(id, Stopwatch.GetTimestamp()), ct).ConfigureAwait(false);
        Metricas.Incrementar("aceitos");
    }

    /// <summary>Rejeição explícita: TryWrite falha quando a fila está cheia; a API responde 429.</summary>
    public bool TentarEnfileirar(PedidoId id)
    {
        if (Opcoes.ModoCheia != BoundedChannelFullMode.Wait)
        {   // nos modos de descarte o TryWrite sempre aceita e o canal descarta outro item
            _canal.Writer.TryWrite(new ProcessarPedidoJob(id, Stopwatch.GetTimestamp()));
            Metricas.Incrementar("aceitos");
            return true;
        }
        if (_canal.Writer.TryWrite(new ProcessarPedidoJob(id, Stopwatch.GetTimestamp()))) { Metricas.Incrementar("aceitos"); return true; }
        Metricas.Incrementar("rejeitados");
        return false;
    }

    /// <summary>Encerramento: impede novos itens; os pendentes ainda podem ser drenados pelos consumidores.</summary>
    public void Concluir() => _canal.Writer.TryComplete();
}

/// <summary>Limita o acesso a um recurso escasso (ex.: conexões do banco) e registra o pico observado.</summary>
public sealed class LimitadorConcorrencia(int limite) : IDisposable
{
    public void Dispose() => _sem.Dispose();
    private readonly SemaphoreSlim _sem = new(limite, limite);
    private int _ativos, _pico;
    public int Limite => limite;
    public int Pico => Volatile.Read(ref _pico);

    public async Task<T> ExecutarAsync<T>(Func<CancellationToken, Task<T>> acao, CancellationToken ct)
    {
        var espera = Telemetria.Fonte.StartActivity("banco.espera");
        try { await _sem.WaitAsync(ct).ConfigureAwait(false); }
        finally { espera?.Dispose(); }
        using var operacao = Telemetria.Fonte.StartActivity("banco.operacao");
        try
        {
            var agora = Interlocked.Increment(ref _ativos);
            int pico;
            while (agora > (pico = Volatile.Read(ref _pico)) && Interlocked.CompareExchange(ref _pico, agora, pico) != pico) { }
            return await acao(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _ativos);
            _sem.Release(); // sempre devolvido, inclusive em exceção
        }
    }
}
