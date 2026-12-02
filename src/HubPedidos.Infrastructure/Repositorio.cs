using System.Collections.Concurrent;
using HubPedidos.Application;
using HubPedidos.Application.Fila;
using HubPedidos.Domain;

namespace HubPedidos.Infrastructure;

/// <summary>
/// Repositório em memória que simula um banco: latência configurável por operação e
/// teto de concorrência (como um pool de conexões). Usado também como "banco efêmero" nos testes.
/// </summary>
public sealed class RepositorioPedidosEmMemoria(TimeSpan latencia, LimitadorConcorrencia limitador) : IRepositorioPedidos
{
    private readonly ConcurrentDictionary<PedidoId, Pedido> _dados = new();
    private readonly ConcurrentQueue<PedidoId> _ordem = new();
    public int Operacoes => _operacoes;
    private int _operacoes;

    private Task<T> Banco<T>(Func<T> acao, CancellationToken ct) => limitador.ExecutarAsync(async c =>
    {
        Interlocked.Increment(ref _operacoes);
        if (latencia > TimeSpan.Zero) await Task.Delay(latencia, c).ConfigureAwait(false);
        return acao();
    }, ct);

    public Task AdicionarAsync(Pedido pedido, CancellationToken ct) => Banco(() =>
    {
        if (!_dados.TryAdd(pedido.Id, pedido)) throw new InvalidOperationException("Pedido duplicado.");
        _ordem.Enqueue(pedido.Id); return true;
    }, ct);

    public Task<Pedido?> ObterAsync(PedidoId id, CancellationToken ct) => Banco(() => _dados.GetValueOrDefault(id), ct);
    public Task SalvarStatusAsync(Pedido pedido, CancellationToken ct) => Banco(() => true, ct);
    public Task<int> ContarAsync(CancellationToken ct) => Banco(() => _dados.Count, ct);
    public Task<IReadOnlyList<Pedido>> ListarAsync(int pagina, int tamanho, CancellationToken ct) =>
        Banco<IReadOnlyList<Pedido>>(() => _ordem.Skip((pagina - 1) * tamanho).Take(tamanho).Select(id => _dados[id]).ToList(), ct);
}
