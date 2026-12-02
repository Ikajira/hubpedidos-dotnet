using System.Diagnostics;

namespace HubPedidos.Application;

/// <summary>Fonte de rastreamento da aplicação. Sem listener ativo, StartActivity devolve null e o custo é desprezível.</summary>
public static class Telemetria
{
    public const string NomeFonte = "HubPedidos";
    public static readonly ActivitySource Fonte = new(NomeFonte);
}
