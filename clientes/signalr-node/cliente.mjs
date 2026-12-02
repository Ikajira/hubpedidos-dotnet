// Cliente SignalR de demonstração (unidade 7): estados de conexão, autorização no servidor,
// reconexão automática através de um proxy de falha controlado, reconciliação via HTTP e streaming com cancelamento.
// Uso: API=http://127.0.0.1:5092 node cliente.mjs
import * as signalR from "@microsoft/signalr";
import net from "node:net";

const API = process.env.API ?? "http://127.0.0.1:5092";
const alvo = new URL(API);
const PORTA_PROXY = 5093;
const espera = ms => new Promise(r => setTimeout(r, ms));
const log = (...a) => console.log(new Date().toISOString().slice(11, 23), ...a);

// ── Proxy TCP de falha controlada: derruba conexões e recusa novas durante uma janela ──
const conexoes = new Set();
let bloqueado = false;
const proxy = net.createServer(cliente => {
  if (bloqueado) { cliente.destroy(); return; }
  const servidor = net.connect(Number(alvo.port), alvo.hostname);
  const fim = () => { cliente.destroy(); servidor.destroy(); conexoes.delete(cliente); conexoes.delete(servidor); };
  for (const s of [cliente, servidor]) { conexoes.add(s); s.on("error", fim); s.on("close", fim); }
  cliente.pipe(servidor); servidor.pipe(cliente);
});
await new Promise(r => proxy.listen(PORTA_PROXY, "127.0.0.1", r));
async function falhaDeRede(ms) {
  log(`[proxy] queda de rede simulada por ${ms} ms`);
  bloqueado = true; for (const s of conexoes) s.destroy();
  await espera(ms); bloqueado = false;
  log("[proxy] rede restabelecida");
}

async function http(token, metodo, caminho, corpo) {
  const r = await fetch(API + caminho, {
    method: metodo, body: corpo ? JSON.stringify(corpo) : undefined,
    headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" }
  });
  return { status: r.status, corpo: r.status === 204 ? null : await r.json().catch(() => null) };
}

function criarCliente(nome, token) {
  const acompanhados = new Set();
  const eventos = [];
  let acoesHabilitadas = false;
  const conn = new signalR.HubConnectionBuilder()
    .withUrl(`http://127.0.0.1:${PORTA_PROXY}/hubs/pedidos`, {
      accessTokenFactory: () => token, transport: signalR.HttpTransportType.WebSockets, skipNegotiation: true
    })
    .withAutomaticReconnect([0, 500, 1000, 2000, 4000])
    .configureLogging(signalR.LogLevel.None)
    .build();

  conn.on("PedidoAtualizado", ev => { eventos.push(ev); log(`[${nome}] evento PedidoAtualizado ${JSON.stringify(ev)}`); });
  conn.onreconnecting(() => { acoesHabilitadas = false; log(`[${nome}] estado: Reconectando (ações dependentes da conexão desabilitadas)`); });
  conn.onreconnected(async () => {
    log(`[${nome}] estado: Conectado após reconexão; reautorizando grupos e reconciliando por HTTP`);
    for (const id of [...acompanhados]) {
      const ok = await conn.invoke("AcompanharPedido", id);          // o servidor revalida a permissão
      if (!ok) { acompanhados.delete(id); log(`[${nome}] permissão revogada para ${id.slice(0, 8)}…, removido`); continue; }
      const r = await http(token, "GET", `/api/v2/pedidos/${id}`);     // cobre eventos perdidos durante a queda
      log(`[${nome}] reconciliação HTTP ${id.slice(0, 8)}…: status=${r.corpo.status} versão=${r.corpo.versao}`);
    }
    acoesHabilitadas = true;
  });
  conn.onclose(() => { acoesHabilitadas = false; log(`[${nome}] estado: Desconectado`); });

  return {
    conn, eventos, acompanhados,
    get habilitado() { return acoesHabilitadas; },
    async iniciar() { await conn.start(); acoesHabilitadas = true; log(`[${nome}] estado: Conectado (HubConnectionState.${conn.state})`); },
    async acompanhar(id) {
      const ok = await conn.invoke("AcompanharPedido", id);
      log(`[${nome}] AcompanharPedido(${id.slice(0, 8)}…) => ${ok ? "autorizado" : "negado pelo servidor"}`);
      if (ok) acompanhados.add(id);
      return ok;
    }
  };
}

const pedido = { cliente: "ana", regiao: "Sul", prioridade: "Normal", itens: [{ sku: "TECLADO", quantidade: 1, precoUnitario: 199.9 }] };
const ana = criarCliente("ana", "cliente:ana");
const bia = criarCliente("bia", "cliente:bia");
await ana.iniciar(); await bia.iniciar();

// 1) Autorização antes do grupo
const p1 = (await http("cliente:ana", "POST", "/api/pedidos", pedido)).corpo.id;
log(`[ana] pedido criado ${p1.slice(0, 8)}…`);
await ana.acompanhar(p1);
await bia.acompanhar(p1);
await espera(1500);

// 2) Queda de rede: o evento de P2 acontece enquanto o cliente está desconectado
const p2 = (await http("cliente:ana", "POST", "/api/pedidos", pedido)).corpo.id;
log(`[ana] pedido criado ${p2.slice(0, 8)}…`);
await ana.acompanhar(p2);
await falhaDeRede(2500);
await espera(2500);

// 3) Streaming de progresso com cancelamento pelo cliente
await new Promise(resolve => {
  const recebidos = [];
  const sub = ana.conn.stream("Progresso", p1, 20).subscribe({
    next: v => { recebidos.push(v); if (recebidos.length === 4) { sub.dispose(); log(`[ana] stream Progresso: ${recebidos.join("% → ")}% ... cancelado pelo cliente`); resolve(); } },
    error: e => { log("[ana] erro no stream", e.message); resolve(); },
    complete: () => resolve()
  });
});

log(`Resumo: ana recebeu ${ana.eventos.length} evento(s) por SignalR; bia recebeu ${bia.eventos.length}.`);
const eventoP2 = ana.eventos.some(e => e.pedidoId === p2);
log(`Evento de ${p2.slice(0, 8)}… chegou por SignalR? ${eventoP2 ? "sim" : "não (perdido na queda; estado recuperado pela reconciliação HTTP)"}`);
await ana.conn.stop(); await bia.conn.stop();
proxy.close();
