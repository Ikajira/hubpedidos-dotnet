using System.Reflection;
using System.Threading.Channels;
using HubPedidos.Application;
using HubPedidos.Application.Fila;
using HubPedidos.Domain;
using HubPedidos.Infrastructure;

namespace HubPedidos.Api;

/// <summary>Registros por módulo, chamados pelo composition root. Tempos de vida justificados em comentário.</summary>
public static class Modulos
{
    public static IServiceCollection AddModuloPedidos(this IServiceCollection s, IConfiguration cfg)
    {
        // Singleton: catálogo imutável, construído uma vez por reflexão restrita.
        s.AddSingleton(_ => CatalogoProcessadores.Descobrir(typeof(Pedido).Assembly, typeof(IProcessadorPedido).Namespace!));
        s.AddSingleton(TimeProvider.System);
        // Singleton: limita o "banco" para toda a aplicação, como um pool de conexões.
        s.AddSingleton(_ => new LimitadorConcorrencia(cfg.GetValue("Banco:LimiteConexoes", 4)));
        // Singleton: o armazenamento em memória É o estado; com EF Core seria Scoped (DbContext).
        s.AddSingleton<IRepositorioPedidos>(sp => new RepositorioPedidosEmMemoria(
            TimeSpan.FromMilliseconds(cfg.GetValue("Banco:LatenciaMs", 2)), sp.GetRequiredService<LimitadorConcorrencia>()));
        // Scoped: caso de uso por requisição, sem estado compartilhado.
        s.AddScoped<ServicoPedidos>();
        return s;
    }

    public static IServiceCollection AddModuloProcessamento(this IServiceCollection s, IConfiguration cfg)
    {
        var opcoes = new OpcoesFila(cfg.GetValue("Fila:Capacidade", 100),
            cfg.GetValue("Fila:ModoCheia", BoundedChannelFullMode.Wait), cfg.GetValue("Fila:Consumidores", 4), cfg.GetValue("Banco:LimiteConexoes", 4));
        s.AddSingleton(opcoes);
        s.AddSingleton<FilaPedidos>();               // Singleton: o canal é único na aplicação
        s.AddSingleton<TrabalhadorFila>();
        s.AddHostedService(sp => sp.GetRequiredService<TrabalhadorFila>());
        s.AddHostedService<ColetorDiagnostico>(); // inerte sem Diagnostico:Pasta
        return s;
    }

    public static IServiceCollection AddModuloNotificacoes(this IServiceCollection s)
    {
        s.AddSignalR();
        // Singleton: depende apenas de IHubContext, que também é singleton.
        s.AddSingleton<INotificadorPedidos, NotificadorSignalR>();
        return s;
    }

    public static Assembly AssemblyDominio => typeof(Pedido).Assembly;
}
