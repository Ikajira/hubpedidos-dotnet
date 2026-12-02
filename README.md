# HubPedidos

Projeto prático da disciplina **Programação Aplicada em .NET**
Curso Superior de Tecnologia em Análise e Desenvolvimento de Sistemas, UNIP
Aluno: Kaique Aleixo Vieira de Souza, RA 2526028

Hub de pedidos em .NET 10 com API mínima, fila assíncrona com `Channel<T>`,
processamento em segundo plano, notificações em tempo real com SignalR,
importação de arquivos, telemetria e testes automatizados. O relatório da
disciplina descreve cada roteiro e traz as evidências de execução.

## Requisitos

- SDK .NET 10
- Node.js 18 ou superior (somente para o cliente SignalR de exemplo)

## Como executar

```bash
dotnet run --project src/HubPedidos.Api
dotnet run -c Release --project tests/HubPedidos.Tests
dotnet run -c Release --project tests/HubPedidos.Tests -- --repeticoes 20
dotnet run -c Release --project bench/HubPedidos.Bench
dotnet run -c Release --project bench/HubPedidos.Carga -- fila
cd clientes/signalr-node && npm install && node cliente.mjs
./revisar.sh
```

Os projetos da pasta `extras/` (EF Core e BenchmarkDotNet) precisam de acesso
ao NuGet.org para restaurar os pacotes.

## Estrutura

| Pasta | Conteúdo |
|---|---|
| `src/HubPedidos.Domain` | Entidades, regras e processadores do pedido |
| `src/HubPedidos.Application` | Casos de uso, fila, importação e contratos |
| `src/HubPedidos.Infrastructure` | Repositório em memória e trabalhador da fila |
| `src/HubPedidos.Api` | Endpoints, segurança, diagnóstico e hub SignalR |
| `tests/HubPedidos.Tests` | Testes de unidade e integração |
| `bench/` | Medições de desempenho e carga |
| `evidencias/` | Saídas de execução usadas no relatório |
