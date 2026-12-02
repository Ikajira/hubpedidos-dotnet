using System.Buffers;
using System.Globalization;
using System.Text;
using HubPedidos.Application.Contratos;

namespace HubPedidos.Application.Importacao;

/// <summary>
/// Formato de lote (uma linha por pedido):  cliente;regiao;prioridade;SKU:qtd:preco|SKU:qtd:preco
/// As três implementações devem produzir exatamente o mesmo resultado (teste de equivalência).
/// </summary>
public static class ImportadorBaseline
{
    public static List<CriarPedidoRequest> Importar(string conteudo)
    {
        var resultado = new List<CriarPedidoRequest>();
        foreach (var linha in conteudo.Split('\n'))
        {
            var l = linha.TrimEnd('\r');
            if (l.Length == 0) continue;
            var campos = l.Split(';');
            if (campos.Length != 4) throw new FormatException($"Linha com {campos.Length} campos: '{l}'.");
            var itens = new List<ItemRequest>();
            foreach (var parte in campos[3].Split('|'))
            {
                var p = parte.Split(':');
                if (p.Length != 3) throw new FormatException($"Item malformado: '{parte}'.");
                itens.Add(new ItemRequest(p[0], int.Parse(p[1], CultureInfo.InvariantCulture), decimal.Parse(p[2], CultureInfo.InvariantCulture)));
            }
            resultado.Add(new CriarPedidoRequest(campos[0], campos[1], campos[2], itens));
        }
        return resultado;
    }
}

/// <summary>Versão com ReadOnlySpan&lt;char&gt;: recorta campos sem criar strings intermediárias para números e separadores.</summary>
public static class ImportadorSpan
{
    public static CriarPedidoRequest ParseLinha(ReadOnlySpan<char> l)
    {
        Span<Range> campos = stackalloc Range[5];
        if (l.Split(campos, ';') != 4) throw new FormatException($"Linha com número de campos inválido: '{l}'.");
        var itensTexto = l[campos[3]];
        var itens = new List<ItemRequest>(itensTexto.Count('|') + 1);
        Span<Range> partes = stackalloc Range[4];
        foreach (var faixa in itensTexto.Split('|'))
        {
            var item = itensTexto[faixa];
            if (item.Split(partes, ':') != 3) throw new FormatException($"Item malformado: '{item}'.");
            itens.Add(new ItemRequest(item[partes[0]].ToString(),
                int.Parse(item[partes[1]], CultureInfo.InvariantCulture),
                decimal.Parse(item[partes[2]], CultureInfo.InvariantCulture)));
        }
        return new CriarPedidoRequest(l[campos[0]].ToString(), l[campos[1]].ToString(), l[campos[2]].ToString(), itens);
    }

    public static List<CriarPedidoRequest> Importar(string conteudo)
    {
        var resultado = new List<CriarPedidoRequest>();
        foreach (var faixa in conteudo.AsSpan().Split('\n'))
        {
            var l = conteudo.AsSpan()[faixa].TrimEnd('\r');
            if (!l.IsEmpty) resultado.Add(ParseLinha(l));
        }
        return resultado;
    }
}

public sealed class LimiteExcedidoException(string m) : Exception(m);

/// <summary>
/// Leitura incremental de um Stream UTF-8 com buffer alugado do ArrayPool, limite total de bytes e cancelamento.
/// O buffer é devolvido em finally, inclusive em falha ou cancelamento; só a fatia válida é processada.
/// </summary>
public sealed class ImportadorIncremental(int tamanhoBuffer = 16 * 1024, long limiteBytes = 50 * 1024 * 1024, bool limparBuffer = false)
{
    public int AlugueisAtivos => _alugueis;
    private int _alugueis;

    public async IAsyncEnumerable<CriarPedidoRequest> LerAsync(Stream origem, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(tamanhoBuffer);
        var chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(tamanhoBuffer) + 1024);
        Interlocked.Increment(ref _alugueis);
        var decoder = Encoding.UTF8.GetDecoder();
        var pendente = new StringBuilder();
        long total = 0;
        try
        {
            int lidos;
            while ((lidos = await origem.ReadAsync(bytes.AsMemory(0, tamanhoBuffer), ct).ConfigureAwait(false)) > 0)
            {
                total += lidos;
                if (total > limiteBytes) throw new LimiteExcedidoException($"Lote excede {limiteBytes} bytes.");
                // o decoder preserva sequências UTF-8 multibyte quebradas entre dois blocos
                var n = decoder.GetChars(bytes, 0, lidos, chars, 0, flush: false);
                foreach (var linha in ExtrairLinhas(chars.AsSpan(0, n), pendente)) yield return linha;
            }
            var resto = decoder.GetChars(bytes, 0, 0, chars, 0, flush: true);
            pendente.Append(chars, 0, resto);
            if (pendente.Length > 0) yield return ImportadorSpan.ParseLinha(pendente.ToString().AsSpan().TrimEnd('\r'));
        }
        finally
        {
            if (limparBuffer) Array.Clear(bytes, 0, tamanhoBuffer); // dado sensível: custo extra justificado
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<char>.Shared.Return(chars, clearArray: limparBuffer);
            Interlocked.Decrement(ref _alugueis);
        }
    }

    private static List<CriarPedidoRequest> ExtrairLinhas(ReadOnlySpan<char> bloco, StringBuilder pendente)
    {
        var saida = new List<CriarPedidoRequest>();
        int idx;
        while ((idx = bloco.IndexOf('\n')) >= 0)
        {
            var parte = bloco[..idx];
            if (pendente.Length > 0)
            {
                pendente.Append(parte);
                var completa = pendente.ToString().AsSpan().TrimEnd('\r');
                if (!completa.IsEmpty) saida.Add(ImportadorSpan.ParseLinha(completa));
                pendente.Clear();
            }
            else
            {
                var l = parte.TrimEnd('\r');
                if (!l.IsEmpty) saida.Add(ImportadorSpan.ParseLinha(l));
            }
            bloco = bloco[(idx + 1)..];
        }
        pendente.Append(bloco);
        return saida;
    }
}

/// <summary>Escrita de recibos em lote: flush a cada N linhas em vez de por item.</summary>
public static class EscritorRecibos
{
    public static async Task<int> EscreverAsync(Stream destino, IEnumerable<string> linhas, int tamanhoLote, CancellationToken ct)
    {
        await using var w = new StreamWriter(destino, new UTF8Encoding(false), 16 * 1024, leaveOpen: true);
        int flushes = 0, i = 0;
        foreach (var l in linhas)
        {
            ct.ThrowIfCancellationRequested();
            await w.WriteLineAsync(l.AsMemory(), ct).ConfigureAwait(false);
            if (++i % tamanhoLote == 0) { await w.FlushAsync(ct).ConfigureAwait(false); flushes++; }
        }
        await w.FlushAsync(ct).ConfigureAwait(false); flushes++;
        return flushes;
    }
}
