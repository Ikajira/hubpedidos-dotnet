using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using static HubPedidos.Domain.CategoriaProcessamento;

namespace HubPedidos.Domain;

/// <summary>Identificador forte do pedido (value object). Implementa IParsable para conversões seguras na fronteira.</summary>
public readonly record struct PedidoId(Guid Valor) : IParsable<PedidoId>
{
    public static PedidoId Novo() => new(Guid.NewGuid());
    public override string ToString() => Valor.ToString("N");

    public static PedidoId Parse(string s, IFormatProvider? provider) =>
        TryParse(s, provider, out var id) ? id : throw new FormatException($"PedidoId inválido: '{s}'.");

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out PedidoId result)
    {
        result = default;
        if (!Guid.TryParse(s, out var g) || g == Guid.Empty) return false;
        result = new PedidoId(g);
        return true;
    }
}

public enum Regiao { Sudeste, Sul, CentroOeste, Nordeste, Norte }
public enum Prioridade { Normal, Alta }
public enum CategoriaProcessamento { Invalido, Padrao, Prioritario, AltoValor, Remoto }
public enum StatusPedido { Recebido, EmProcessamento, Processado, Falhou }

/// <summary>Item imutável; a validação acontece no método de fábrica.</summary>
public sealed record ItemPedido
{
    public string Sku { get; }
    public int Quantidade { get; }
    public decimal PrecoUnitario { get; }
    public decimal Subtotal => Quantidade * PrecoUnitario;

    private ItemPedido(string sku, int quantidade, decimal preco) => (Sku, Quantidade, PrecoUnitario) = (sku, quantidade, preco);

    public static ItemPedido Criar(string sku, int quantidade, decimal precoUnitario)
    {
        if (string.IsNullOrWhiteSpace(sku) || sku.Length > 20) throw new DomainException("SKU deve ter de 1 a 20 caracteres.");
        if (quantidade is < 1 or > 1_000) throw new DomainException($"Quantidade {quantidade} fora do intervalo 1..1000.");
        if (precoUnitario is <= 0 or > 1_000_000m) throw new DomainException($"Preço {precoUnitario.ToString(CultureInfo.InvariantCulture)} inválido.");
        return new ItemPedido(sku.Trim().ToUpperInvariant(), quantidade, decimal.Round(precoUnitario, 2));
    }
}

/// <summary>Entidade Pedido. Itens em ImmutableArray: imutabilidade profunda, sem lista mutável compartilhada.</summary>
public sealed class Pedido
{
    public PedidoId Id { get; }
    public string Cliente { get; }
    public Regiao Regiao { get; }
    public Prioridade Prioridade { get; }
    public ImmutableArray<ItemPedido> Itens { get; }
    public DateTimeOffset CriadoEm { get; }
    public StatusPedido Status { get; private set; } = StatusPedido.Recebido;
    public int Versao { get; private set; } = 1;
    public DateTimeOffset AtualizadoEm { get; private set; }
    public decimal Total
    {
        get
        {   // laço sobre o enumerador struct do ImmutableArray: sem alocação (o Sum do LINQ alocava 56 B por chamada)
            var t = 0m;
            foreach (var i in Itens) t += i.Subtotal;
            return t;
        }
    }

    public Pedido(PedidoId id, string cliente, Regiao regiao, Prioridade prioridade, IEnumerable<ItemPedido> itens, DateTimeOffset criadoEm)
    {
        if (string.IsNullOrWhiteSpace(cliente)) throw new DomainException("Cliente é obrigatório.");
        var lista = itens.ToImmutableArray();
        if (lista.IsEmpty) throw new DomainException("Pedido precisa de ao menos um item.");
        (Id, Cliente, Regiao, Prioridade, Itens, CriadoEm, AtualizadoEm) = (id, cliente.Trim(), regiao, prioridade, lista, criadoEm, criadoEm);
    }

    public void AlterarStatus(StatusPedido novo, DateTimeOffset quando)
    {
        if (Status == novo) return;
        Status = novo; Versao++; AtualizadoEm = quando;
    }
}

public sealed class DomainException(string mensagem) : Exception(mensagem);

/// <summary>Classificação por pattern matching. A ordem dos braços importa: inválido primeiro, depois regras mais específicas.</summary>
public static class ClassificadorPedido
{
    public const decimal LimiteAltoValor = 5_000m;

    public static CategoriaProcessamento Classificar(Pedido? pedido) =>
      pedido switch
      {
          null => Invalido,
          { Itens.IsDefaultOrEmpty: true } => Invalido,
          { Total: <= 0 } => Invalido,
          { Prioridade: Prioridade.Alta } => Prioritario,
          { Total: >= LimiteAltoValor } => AltoValor,
          { Regiao: Regiao.Norte or Regiao.Nordeste, Itens.Length: > 5 }
              => Remoto,
          _ => Padrao
      };

    /// <summary>Padrão de lista: identifica pedidos de item único de alto valor (caso-limite documentado).</summary>
    public static bool ItemUnicoCaro(Pedido p) => p.Itens.AsSpan() is [{ Subtotal: >= LimiteAltoValor }];
}
