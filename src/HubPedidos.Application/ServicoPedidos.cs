using HubPedidos.Application.Contratos;
using HubPedidos.Domain;

namespace HubPedidos.Application;

public sealed record ResultadoCriacao(Pedido Pedido, CategoriaProcessamento Categoria, string Encaminhamento);

/// <summary>Caso de uso de pedidos. Recebe dependências por construtor (sem service locator).</summary>
public sealed class ServicoPedidos(IRepositorioPedidos repositorio, CatalogoProcessadores catalogo, TimeProvider relogio)
{
    public async Task<ResultadoCriacao> CriarAsync(CriarPedidoRequest request, CancellationToken ct)
    {
        var pedido = MapeadorPedidos.ParaDominio(request, relogio.GetUtcNow());
        var categoria = ClassificadorPedido.Classificar(pedido);
        var encaminhamento = catalogo.Obter(categoria).Processar(pedido);
        await repositorio.AdicionarAsync(pedido, ct).ConfigureAwait(false);
        return new ResultadoCriacao(pedido, categoria, encaminhamento);
    }

    public Task<Pedido?> ObterAsync(PedidoId id, CancellationToken ct) => repositorio.ObterAsync(id, ct);
}
