using HubPedidos.Application.Contratos;
using HubPedidos.Application.Importacao;
using HubPedidos.Domain;
using Microsoft.AspNetCore.Diagnostics;

namespace HubPedidos.Api;

/// <summary>Traduz exceções de regra para ProblemDetails com status adequado; o resto vira 500 sem detalhes internos.</summary>
public sealed class TradutorExcecoes(IProblemDetailsService problemas) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        (int status, string titulo)? mapa = exception switch
        {
            ValidacaoException or DomainException or FormatException => (400, "Requisição inválida"),
            LimiteExcedidoException => (413, "Lote muito grande"),
            _ => null
        };
        if (mapa is not { } m) return false;
        httpContext.Response.StatusCode = m.status;
        return await problemas.TryWriteAsync(new()
        {
            HttpContext = httpContext,
            ProblemDetails = { Status = m.status, Title = m.titulo, Detail = exception.Message }
        });
    }
}
