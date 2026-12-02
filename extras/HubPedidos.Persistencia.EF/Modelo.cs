using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HubPedidos.Persistencia.EF;

// Modelo de persistência separado do domínio: o domínio continua imutável e sem atributos de ORM.
public sealed class PedidoRegistro
{
    public Guid Id { get; set; }
    public string Cliente { get; set; } = "";
    public string Regiao { get; set; } = "";
    public string Prioridade { get; set; } = "";
    public string Status { get; set; } = "Recebido";
    public decimal Total { get; set; }
    public DateTimeOffset CriadoEm { get; set; }
    public int Versao { get; set; } = 1;                  // token de concorrência otimista
    public List<ItemRegistro> Itens { get; set; } = [];
    public Metadados Metadados { get; set; } = new();     // tipo complexo: relacional ou JSON (comparação da etapa 4)
}

public sealed class ItemRegistro
{
    public int Id { get; set; }
    public Guid PedidoId { get; set; }
    public string Sku { get; set; } = "";
    public int Quantidade { get; set; }
    public decimal PrecoUnitario { get; set; }
}

public sealed class Metadados
{
    public string Canal { get; set; } = "site";
    public string? Cupom { get; set; }
}

public sealed class PedidosDbContext(DbContextOptions<PedidosDbContext> o, bool metadadosEmJson = false) : DbContext(o)
{
    public DbSet<PedidoRegistro> Pedidos => Set<PedidoRegistro>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PedidoRegistro>(e =>
        {
            e.ToTable("Pedidos");
            e.HasKey(p => p.Id);
            e.Property(p => p.Cliente).HasMaxLength(100).IsRequired();
            e.Property(p => p.Regiao).HasMaxLength(20).IsRequired();
            e.Property(p => p.Prioridade).HasMaxLength(10).IsRequired();
            e.Property(p => p.Status).HasMaxLength(20).IsRequired();
            e.Property(p => p.Total).HasPrecision(18, 2);
            e.Property(p => p.Versao).IsConcurrencyToken();
            // índices pensados para o painel: filtro por status/região com ordenação por data
            e.HasIndex(p => new { p.Status, p.CriadoEm }).HasDatabaseName("IX_Pedidos_Status_CriadoEm");
            e.HasIndex(p => new { p.Cliente, p.CriadoEm }).HasDatabaseName("IX_Pedidos_Cliente_CriadoEm");
            e.HasMany(p => p.Itens).WithOne().HasForeignKey(i => i.PedidoId).OnDelete(DeleteBehavior.Cascade);
            ConfigurarMetadados(e.ComplexProperty(p => p.Metadados), metadadosEmJson);
        });
        b.Entity<ItemRegistro>(e =>
        {
            e.ToTable("ItensPedido");
            e.Property(i => i.Sku).HasMaxLength(20).IsRequired();
            e.Property(i => i.PrecoUnitario).HasPrecision(18, 2);
        });
    }

    private static void ConfigurarMetadados(ComplexPropertyBuilder<Metadados> m, bool json)
    {
        if (json) m.ToJson("Metadados");                 // uma coluna JSON (conferir suporte do provedor e da versão)
        else
        {                                                // colunas relacionais Metadados_Canal / Metadados_Cupom
            m.Property(x => x.Canal).HasColumnName("Metadados_Canal").HasMaxLength(20);
            m.Property(x => x.Cupom).HasColumnName("Metadados_Cupom").HasMaxLength(30);
        }
    }
}

/// <summary>Conta comandos SQL por escopo: permite teste que falha com excesso de roundtrips (N+1).</summary>
public sealed class ContadorComandos : DbCommandInterceptor
{
    public int Total;
    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand c, CommandExecutedEventData d, DbDataReader r, CancellationToken ct = default)
    { Interlocked.Increment(ref Total); return ValueTask.FromResult(r); }
    public override DbDataReader ReaderExecuted(DbCommand c, CommandExecutedEventData d, DbDataReader r)
    { Interlocked.Increment(ref Total); return r; }
}
