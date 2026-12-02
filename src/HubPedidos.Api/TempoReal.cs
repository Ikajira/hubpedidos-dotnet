using System.Runtime.CompilerServices;
using HubPedidos.Application;
using HubPedidos.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace HubPedidos.Api;

/// <summary>Evento mínimo enviado ao cliente: sem objeto de domínio e sem dados sensíveis.</summary>
public sealed record PedidoAtualizado(string PedidoId, string Status, int Versao, DateTimeOffset Instante);

[Authorize]
public sealed class PedidosHub(IRepositorioPedidos repositorio) : Hub
{
    public static string Grupo(string id) => "pedido-" + id;

    /// <summary>A autorização é verificada AQUI, antes de entrar no grupo. O grupo é só roteamento.</summary>
    public async Task<bool> AcompanharPedido(string id)
    {
        if (!PedidoId.TryParse(id, null, out var pid)) return false;
        var pedido = await repositorio.ObterAsync(pid, Context.ConnectionAborted);
        if (pedido is null || !Autorizacao.PodeVer(Context.User!, pedido.Cliente)) return false;
        await Groups.AddToGroupAsync(Context.ConnectionId, Grupo(id), Context.ConnectionAborted);
        return true;
    }

    public Task DeixarDeAcompanhar(string id) => Groups.RemoveFromGroupAsync(Context.ConnectionId, Grupo(id));

    /// <summary>Streaming de progresso com cancelamento pelo cliente.</summary>
    public async IAsyncEnumerable<int> Progresso(string id, int passos, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!PedidoId.TryParse(id, null, out var pid) || await repositorio.ObterAsync(pid, ct) is not { } p || !Autorizacao.PodeVer(Context.User!, p.Cliente)) yield break;
        for (var i = 1; i <= passos; i++) { await Task.Delay(50, ct); yield return i * 100 / passos; }
    }
}

public sealed class NotificadorSignalR(IHubContext<PedidosHub> hub) : INotificadorPedidos
{
    public Task PedidoAtualizadoAsync(Pedido pedido, CancellationToken ct) =>
        hub.Clients.Group(PedidosHub.Grupo(pedido.Id.ToString()))
            .SendAsync("PedidoAtualizado", new PedidoAtualizado(pedido.Id.ToString(), pedido.Status.ToString(), pedido.Versao, pedido.AtualizadoEm), ct);
}
