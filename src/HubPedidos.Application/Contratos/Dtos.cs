using HubPedidos.Domain;

namespace HubPedidos.Application.Contratos;

// DTOs de entrada e saída: records imutáveis, com coleções somente leitura.
public sealed record ItemRequest(string Sku, int Quantidade, decimal PrecoUnitario);
public sealed record CriarPedidoRequest(string Cliente, string Regiao, string Prioridade, IReadOnlyList<ItemRequest> Itens);

/// <summary>Contrato v1 (cliente legado): total como número e status em texto.</summary>
public sealed record PedidoResponseV1(string Id, string Cliente, string Status, decimal Total, int QuantidadeItens, string Categoria);

/// <summary>Contrato v2: total separado em valor e moeda, itens detalhados e versão para concorrência.</summary>
public sealed record ValorMonetario(decimal Valor, string Moeda);
public sealed record ItemResponse(string Sku, int Quantidade, decimal PrecoUnitario);
public sealed record PedidoResponseV2(string Id, string Cliente, string Status, ValorMonetario Total, IReadOnlyList<ItemResponse> Itens, string Categoria, int Versao, DateTimeOffset AtualizadoEm);

public sealed record PedidoResumo(string Id, string Cliente, string Regiao, decimal Total, string Status);

public sealed class ValidacaoException(IReadOnlyList<string> erros) : Exception(string.Join(" ", erros))
{
    public IReadOnlyList<string> Erros { get; } = erros;
}

/// <summary>Conversões explícitas nas fronteiras. A validação do DTO acontece ANTES de criar o domínio.</summary>
public static class MapeadorPedidos
{
    public static IReadOnlyList<string> Validar(CriarPedidoRequest? r)
    {
        var erros = new List<string>();
        if (r is null) return ["Corpo da requisição ausente."];
        if (string.IsNullOrWhiteSpace(r.Cliente)) erros.Add("Cliente é obrigatório.");
        if (!Enum.TryParse<Regiao>(r.Regiao, true, out _)) erros.Add($"Região '{r.Regiao}' desconhecida.");
        if (!Enum.TryParse<Prioridade>(r.Prioridade, true, out _)) erros.Add($"Prioridade '{r.Prioridade}' desconhecida.");
        if (r.Itens is null || r.Itens.Count == 0) erros.Add("Informe ao menos um item.");
        else
            for (var i = 0; i < r.Itens.Count; i++)
            {
                var it = r.Itens[i];
                if (it.Quantidade is < 1 or > 1000) erros.Add($"Item {i + 1}: quantidade inválida.");
                if (it.PrecoUnitario <= 0) erros.Add($"Item {i + 1}: preço inválido.");
                if (string.IsNullOrWhiteSpace(it.Sku)) erros.Add($"Item {i + 1}: SKU obrigatório.");
            }
        return erros;
    }

    public static Pedido ParaDominio(CriarPedidoRequest r, DateTimeOffset agora)
    {
        var erros = Validar(r);
        if (erros.Count > 0) throw new ValidacaoException(erros);
        return new Pedido(PedidoId.Novo(), r.Cliente, Enum.Parse<Regiao>(r.Regiao, true), Enum.Parse<Prioridade>(r.Prioridade, true),
            r.Itens.Select(i => ItemPedido.Criar(i.Sku, i.Quantidade, i.PrecoUnitario)), agora);
    }

    public static PedidoResponseV1 ParaV1(Pedido p) =>
        new(p.Id.ToString(), p.Cliente, p.Status.ToString(), p.Total, p.Itens.Length, ClassificadorPedido.Classificar(p).ToString());

    public static PedidoResponseV2 ParaV2(Pedido p) =>
        new(p.Id.ToString(), p.Cliente, p.Status.ToString(), new ValorMonetario(p.Total, "BRL"),
            p.Itens.Select(i => new ItemResponse(i.Sku, i.Quantidade, i.PrecoUnitario)).ToList().AsReadOnly(),
            ClassificadorPedido.Classificar(p).ToString(), p.Versao, p.AtualizadoEm);
}
