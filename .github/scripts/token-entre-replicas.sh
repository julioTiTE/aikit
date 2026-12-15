#!/usr/bin/env bash
# Prova de "várias réplicas de verdade": pega o token antifalsificação na réplica A e usa na réplica B.
#   recusa → sem Redis, B não conhece as chaves de A: 400 "Sessão expirada"
#   aceita → com Redis, as chaves são as mesmas: passa da antifalsificação (sem modelo no CI, o agente responde 503)
# O agente só abre "na própria máquina": o port-forward entra no pod pelo localhost dele.
set -euo pipefail
esperado=$1

# Só pods vivos (no meio de uma troca de versão, os antigos ficam "terminando" por alguns segundos)
mapfile -t pods < <(kubectl get pods -l app.kubernetes.io/component=app,app.kubernetes.io/instance=aikit \
  -o jsonpath='{range .items[*]}{.metadata.name}{" "}{.metadata.deletionTimestamp}{"\n"}{end}' | awk 'NF==1 {print $1}')
[ "${#pods[@]}" -ge 2 ] || { echo "esperava 2 réplicas, achei ${#pods[@]}"; exit 1; }
a=${pods[0]}; b=${pods[1]}

kubectl port-forward "pod/$a" 18081:8080 >/dev/null 2>&1 & pa=$!
kubectl port-forward "pod/$b" 18082:8080 >/dev/null 2>&1 & pb=$!
trap 'kill $pa $pb 2>/dev/null || true' EXIT
for porta in 18081 18082; do
  curl -sf --retry 15 --retry-delay 1 --retry-all-errors "http://127.0.0.1:$porta/health" >/dev/null
done

jar=$(mktemp)
config=$(curl -sf -c "$jar" http://127.0.0.1:18081/aikit/agente/config)
token=$(jq -r .token <<<"$config")
header=$(jq -r .header <<<"$config")
codigo=$(curl -s -o /tmp/resposta.json -w '%{http_code}' -b "$jar" -H "$header: $token" \
  -H 'Content-Type: application/json' -d '{"message":"oi"}' http://127.0.0.1:18082/aikit/agente/run)
echo "réplica A ($a) emitiu o token; réplica B ($b) respondeu $codigo: $(cat /tmp/resposta.json)"

case "$esperado" in
  recusa) [ "$codigo" = "400" ] && grep -q "Sessão expirada" /tmp/resposta.json ;;
  aceita) [ "$codigo" != "400" ] ;;
  *) echo "uso: $0 recusa|aceita"; exit 2 ;;
esac
echo "ok: $esperado"
