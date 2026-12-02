#!/usr/bin/env bash
# Revisão automatizada local (mesmos passos do workflow de CI): restore, build com analisadores,
# formatação verificada, testes repetidos em ordem aleatória e resultados legíveis em artefatos/.
set -uo pipefail
cd "$(dirname "$0")"
mkdir -p artefatos
RESUMO=artefatos/revisao.txt
: > "$RESUMO"
etapa() {
  local nome=$1; shift
  local inicio=$(date +%s)
  if "$@" > "artefatos/$nome.log" 2>&1; then
    echo "[OK]    $nome ($(( $(date +%s) - inicio )) s)" | tee -a "$RESUMO"
  else
    echo "[FALHA] $nome ($(( $(date +%s) - inicio )) s) - causa:" | tee -a "$RESUMO"
    grep -E "error|FALHA|Exception:|Formatting|whitespace" "artefatos/$nome.log" | sed 's|'"$PWD"'/||g' | sort -u | head -8 | sed 's/^/          /' | tee -a "$RESUMO"
    echo "Revisão bloqueada na etapa '$nome'." | tee -a "$RESUMO"
    exit 1
  fi
}
etapa restore   dotnet restore HubPedidos.slnx
etapa build     dotnet build HubPedidos.slnx -c Release --no-restore
etapa formato   dotnet format HubPedidos.slnx --verify-no-changes --no-restore --severity error
etapa testes    dotnet run --project tests/HubPedidos.Tests -c Release --no-build -- --repeticoes 3
grep -E "^Resultado" artefatos/testes.log | tee -a "$RESUMO"
echo "Revisão aprovada." | tee -a "$RESUMO"
