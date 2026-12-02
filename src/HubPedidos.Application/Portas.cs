using HubPedidos.Domain;

namespace HubPedidos.Application;

// Interfaces ficam na fronteira que as consome (Application); implementações ficam em Infrastructure.
public interface IRepositorioPedidos
{
    Task AdicionarAsync(Pedido pedido, CancellationToken ct);
    Task<Pedido?> ObterAsync(PedidoId id, CancellationToken ct);
    Task SalvarStatusAsync(Pedido pedido, CancellationToken ct);
    Task<IReadOnlyList<Pedido>> ListarAsync(int pagina, int tamanho, CancellationToken ct);
    Task<int> ContarAsync(CancellationToken ct);
}

public interface INotificadorPedidos
{
    Task PedidoAtualizadoAsync(Pedido pedido, CancellationToken ct);
}

public sealed class NotificadorNulo : INotificadorPedidos
{
    public Task PedidoAtualizadoAsync(Pedido pedido, CancellationToken ct) => Task.CompletedTask;
}
