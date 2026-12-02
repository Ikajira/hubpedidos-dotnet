using System.Diagnostics;
using HubPedidos.Persistencia.EF;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

// Roteiro de evidências da unidade 3 (SQLite em memória; troque por SQL Server para os prints finais).
// Imprime o SQL de cada consulta (sem valores sensíveis), o número de comandos e a comparação normal x compilada.
using var conexao = new SqliteConnection("Data Source=:memory:");
conexao.Open(); // a base em memória vive enquanto a conexão estiver aberta
var contador = new ContadorComandos();
foreach (var json in new[] { false, true })
{
    var opcoes = new DbContextOptionsBuilder<PedidosDbContext>().UseSqlite(conexao)
        .AddInterceptors(contador)
        .LogTo(Console.WriteLine, [DbLoggerCategory.Database.Command.Name], LogLevel.Information)
        .EnableSensitiveDataLogging(false) // parâmetros aparecem como '?'
        .Options;
    await using var db = new PedidosDbContext(opcoes, json);
    await db.Database.EnsureDeletedAsync(); await db.Database.EnsureCreatedAsync();
    Console.WriteLine($"==== Metadados em {(json ? "JSON" : "colunas relacionais")} ====");
    Console.WriteLine(db.Database.GenerateCreateScript());
    var rnd = new Random(42);
    for (var i = 0; i < 5_000; i++)
        db.Pedidos.Add(new PedidoRegistro
        {
            Id = Guid.NewGuid(), Cliente = $"cliente{i % 300}", Regiao = "Sul", Prioridade = "Normal", Status = i % 3 == 0 ? "Processado" : "Recebido",
            Total = rnd.Next(10, 9000), CriadoEm = DateTimeOffset.UnixEpoch.AddMinutes(i), Metadados = new() { Canal = i % 2 == 0 ? "site" : "app" },
            Itens = [.. Enumerable.Range(1, 1 + i % 4).Select(n => new ItemRegistro { Sku = $"S{n}", Quantidade = 1, PrecoUnitario = 10 })]
        });
    await db.SaveChangesAsync(); db.ChangeTracker.Clear();

    contador.Total = 0;
    var pagina = await ConsultasPedidos.PainelAsync(db, "Recebido", 3, 20, default);
    Console.WriteLine($"Painel: {pagina.Itens.Count} itens de {pagina.Total}; comandos SQL = {contador.Total} (esperado 2: COUNT + página)");
    Console.WriteLine($"Canal 'app': {await ConsultasPedidos.ContarPorCanalAsync(db, "app", default)}");

    var id = pagina.Itens[0].Id;
    foreach (var (nome, f) in new (string, Func<Task>)[] {
        ("normal", () => ConsultasPedidos.ObterResumoAsync(db, id, default)),
        ("compilada", () => ConsultasPedidos.ObterResumoCompilado(db, id, default)) })
    {
        for (var i = 0; i < 200; i++) await f();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 5_000; i++) await f();
        Console.WriteLine($"ObterResumo {nome}: {sw.Elapsed.TotalMicroseconds / 5_000:F1} µs/op");
    }
}
