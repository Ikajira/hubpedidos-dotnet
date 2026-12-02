using System.Reflection;

namespace HubPedidos.Domain;

public interface IProcessadorPedido
{
    CategoriaProcessamento Categoria { get; }
    string Processar(Pedido pedido);
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ProcessadorPedidoAttribute(CategoriaProcessamento categoria, int versao) : Attribute
{
    public CategoriaProcessamento Categoria { get; } = categoria;
    public int Versao { get; } = versao;
}

[ProcessadorPedido(CategoriaProcessamento.Padrao, 1)]
public sealed class ProcessadorPadrao : IProcessadorPedido
{
    public CategoriaProcessamento Categoria => CategoriaProcessamento.Padrao;
    public string Processar(Pedido pedido) => $"Fila padrão: {pedido.Itens.Length} item(ns), separação em até 48 h.";
}

[ProcessadorPedido(CategoriaProcessamento.Prioritario, 1)]
public sealed class ProcessadorPrioritario : IProcessadorPedido
{
    public CategoriaProcessamento Categoria => CategoriaProcessamento.Prioritario;
    public string Processar(Pedido pedido) => "Fila expressa: separação em até 4 h.";
}

[ProcessadorPedido(CategoriaProcessamento.AltoValor, 2)]
public sealed class ProcessadorAltoValor : IProcessadorPedido
{
    public CategoriaProcessamento Categoria => CategoriaProcessamento.AltoValor;
    public string Processar(Pedido pedido) => $"Análise antifraude obrigatória (total {pedido.Total:F2}).";
}

[ProcessadorPedido(CategoriaProcessamento.Remoto, 1)]
public sealed class ProcessadorRemoto : IProcessadorPedido
{
    public CategoriaProcessamento Categoria => CategoriaProcessamento.Remoto;
    public string Processar(Pedido pedido) => $"Consolidação de carga para {pedido.Regiao}.";
}

/// <summary>
/// Catálogo construído uma única vez, por reflexão restrita ao assembly e ao namespace informados.
/// Rejeita duplicidade, categoria divergente e ausência de construtor público sem parâmetros.
/// </summary>
public sealed class CatalogoProcessadores
{
    private readonly IReadOnlyDictionary<CategoriaProcessamento, IProcessadorPedido> _mapa;
    public IReadOnlyCollection<CategoriaProcessamento> Categorias => _mapa.Keys.ToList();

    private CatalogoProcessadores(IReadOnlyDictionary<CategoriaProcessamento, IProcessadorPedido> mapa) => _mapa = mapa;

    public static CatalogoProcessadores Descobrir(Assembly assembly, string namespacePermitido)
    {
        var mapa = new Dictionary<CategoriaProcessamento, IProcessadorPedido>();
        var tipos = assembly.GetTypes()
            .Where(t => t.Namespace == namespacePermitido && t is { IsClass: true, IsAbstract: false } && typeof(IProcessadorPedido).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal); // ordem determinística
        foreach (var tipo in tipos)
        {
            var attr = tipo.GetCustomAttribute<ProcessadorPedidoAttribute>()
                ?? throw new InvalidOperationException($"{tipo.Name} implementa IProcessadorPedido sem [ProcessadorPedido].");
            if (tipo.GetConstructor(Type.EmptyTypes) is null)
                throw new InvalidOperationException($"{tipo.Name} precisa de construtor público sem parâmetros.");
            var instancia = (IProcessadorPedido)Activator.CreateInstance(tipo)!;
            if (instancia.Categoria != attr.Categoria)
                throw new InvalidOperationException($"{tipo.Name}: atributo declara {attr.Categoria}, mas a classe processa {instancia.Categoria}.");
            if (!mapa.TryAdd(attr.Categoria, instancia))
                throw new InvalidOperationException($"Categoria {attr.Categoria} registrada em duplicidade ({mapa[attr.Categoria].GetType().Name} e {tipo.Name}).");
        }
        return new CatalogoProcessadores(mapa);
    }

    public IProcessadorPedido Obter(CategoriaProcessamento categoria) =>
        _mapa.TryGetValue(categoria, out var p) ? p : throw new KeyNotFoundException($"Sem processador para {categoria}.");
}
