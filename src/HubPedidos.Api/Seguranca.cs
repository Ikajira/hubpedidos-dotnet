using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace HubPedidos.Api;

/// <summary>
/// Autenticação didática por token simples ("Bearer cliente:NOME" ou "Bearer admin").
/// Em produção seria JWT/OIDC; aqui o foco é a autorização no servidor.
/// </summary>
public sealed class TokenDidaticoHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    public const string Esquema = "TokenDidatico";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? token = Request.Headers.Authorization.ToString() is { Length: > 7 } h && h.StartsWith("Bearer ", StringComparison.Ordinal) ? h[7..]
            : Request.Query["access_token"]; // SignalR envia o token pela query no WebSocket
        if (string.IsNullOrEmpty(token)) return Task.FromResult(AuthenticateResult.NoResult());
        Claim[]? claims = token switch
        {
            "admin" => [new(ClaimTypes.Name, "admin"), new(ClaimTypes.Role, "admin")],
            _ when token.StartsWith("cliente:", StringComparison.Ordinal) && token.Length > 8 => [new(ClaimTypes.Name, token[8..]), new(ClaimTypes.Role, "cliente")],
            _ => null
        };
        if (claims is null) return Task.FromResult(AuthenticateResult.Fail("Token inválido."));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Esquema));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Esquema)));
    }
}

public static class Autorizacao
{
    /// <summary>Regra única de acesso ao pedido, usada pela API e pelo hub.</summary>
    public static bool PodeVer(ClaimsPrincipal usuario, string clienteDoPedido) =>
        usuario.IsInRole("admin") || string.Equals(usuario.Identity?.Name, clienteDoPedido, StringComparison.Ordinal);
}
