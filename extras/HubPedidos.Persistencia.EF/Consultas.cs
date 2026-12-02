using Microsoft.EntityFrameworkCore;

namespace HubPedidos.Persistencia.EF;

public sealed record ResumoPainel(Guid Id, string Cliente, string Regiao, string Status, decimal Total, int QtdItens, DateTimeOffset CriadoEm);
public sealed record Pagina<T>(IReadOnlyList<T> Itens, int Total, int Numero, int Tamanho);

public static class ConsultasPedidos
{
    /// <summary>Painel: projeção direto no banco, sem tracking, ordenação determinística e contagem total.</summary>
    public static async Task<Pagina<ResumoPainel>> PainelAsync(PedidosDbContext db, string? status, int pagina, int tamanho, CancellationToken ct)
    {
        var q = db.Pedidos.AsNoTracking();
        if (status is not null) q = q.Where(p => p.Status == status);
        var total = await q.CountAsync(ct);
        var itens = await q.OrderByDescending(p => p.CriadoEm).ThenBy(p => p.Id)     // desempate pelo Id: página estável
            .Skip((pagina - 1) * tamanho).Take(tamanho)
            .Select(p => new ResumoPainel(p.Id, p.Cliente, p.Regiao, p.Status, p.Total, p.Itens.Count, p.CriadoEm)) // COUNT em subconsulta, sem N+1
            .ToListAsync(ct);
        return new(itens, total, pagina, tamanho);
    }

    /// <summary>Extensão: paginação por cursor (keyset), estável sob inserções e sem custo crescente de OFFSET.</summary>
    public static Task<List<ResumoPainel>> PainelCursorAsync(PedidosDbContext db, DateTimeOffset? antesDe, Guid? idCursor, int tamanho, CancellationToken ct) =>
        db.Pedidos.AsNoTracking()
            .Where(p => antesDe == null || p.CriadoEm < antesDe || (p.CriadoEm == antesDe && p.Id.CompareTo(idCursor!.Value) > 0))
            .OrderByDescending(p => p.CriadoEm).ThenBy(p => p.Id).Take(tamanho)
            .Select(p => new ResumoPainel(p.Id, p.Cliente, p.Regiao, p.Status, p.Total, p.Itens.Count, p.CriadoEm))
            .ToListAsync(ct);

    /// <summary>Consulta estável e repetida, com parâmetro escalar: candidata a consulta compilada.</summary>
    public static Task<ResumoPainel?> ObterResumoAsync(PedidosDbContext db, Guid id, CancellationToken ct) =>
        db.Pedidos.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new ResumoPainel(p.Id, p.Cliente, p.Regiao, p.Status, p.Total, p.Itens.Count, p.CriadoEm))
            .FirstOrDefaultAsync(ct);

    public static readonly Func<PedidosDbContext, Guid, CancellationToken, Task<ResumoPainel?>> ObterResumoCompilado =
        EF.CompileAsyncQuery((PedidosDbContext db, Guid id, CancellationToken ct) =>
            db.Pedidos.AsNoTracking().Where(p => p.Id == id)
              .Select(p => new ResumoPainel(p.Id, p.Cliente, p.Regiao, p.Status, p.Total, p.Itens.Count, p.CriadoEm))
              .FirstOrDefault());

    /// <summary>Alteração: consulta COM tracking no mesmo DbContext; o EF gera UPDATE só da coluna alterada e checa Versao.</summary>
    public static async Task<bool> MarcarProcessadoAsync(PedidosDbContext db, Guid id, CancellationToken ct)
    {
        var p = await db.Pedidos.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return false;
        p.Status = "Processado"; p.Versao++;
        await db.SaveChangesAsync(ct); // DbUpdateConcurrencyException se outra transação alterou a Versao
        return true;
    }

    /// <summary>Filtro dentro do tipo complexo: em JSON vira JSON_VALUE (SQL Server) / json_extract (SQLite).</summary>
    public static Task<int> ContarPorCanalAsync(PedidosDbContext db, string canal, CancellationToken ct) =>
        db.Pedidos.CountAsync(p => p.Metadados.Canal == canal, ct);
}
