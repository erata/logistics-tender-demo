#!/usr/bin/env bash
# Local Kubernetes only: Rancher Desktop or Minikube.
#   scripts/k8s.sh deploy  --context rancher-desktop --engine docker|nerdctl [--tag TAG] [--skip-build]
#   scripts/k8s.sh deploy  --context minikube        --engine minikube       [--tag TAG] [--skip-build]
#   scripts/k8s.sh smoke|status|logs|password|forward|stop --context CONTEXT [--port 8080]
#   scripts/k8s.sh observability|grafana-password --context CONTEXT   (optional stack, see docs/observability.md)
#   scripts/k8s.sh grafana --context CONTEXT [--port 3000]
#   scripts/k8s.sh reset   --context CONTEXT --confirm logistics-demo     (DELETES the database)
set -euo pipefail
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1
ns=logistics-demo
fail() { echo "ERROR: $*" >&2; exit 1; }

command="${1:-}"; [ $# -gt 0 ] && shift
context="" engine="" tag="" port="" confirm="" build=yes
while [ $# -gt 0 ]; do
  case "$1" in
    --skip-build) build=no; shift; continue ;;
    --context|--engine|--tag|--port|--confirm) [ $# -ge 2 ] || fail "$1 needs a value." ;;
    *) fail "Unknown option: $1" ;;
  esac
  case "$1" in
    --context) context="$2" ;; --engine) engine="$2" ;; --tag) tag="$2" ;;
    --port) port="$2" ;; --confirm) confirm="$2" ;;
  esac
  shift 2
done

[ -n "$port" ] || { [ "$command" = grafana ] && port=3000 || port=8080; }

# Safety: the context is always explicit, has a known local name, and points to a loopback or private address.
[ -n "$context" ] || fail "--context is required. The current kubectl context is never used."
case "$context" in
  rancher-desktop|minikube|minikube-*) ;;
  *) fail "Context '$context' is not a known local context (rancher-desktop, minikube, minikube-*)." ;;
esac
server="$(kubectl --context "$context" config view --minify -o 'jsonpath={.clusters[0].cluster.server}')"
host="$(printf '%s' "$server" | sed -E 's#^https?://##; s#[:/].*$##')"
[[ "$host" =~ ^(localhost|127\.[0-9.]+|10\.[0-9.]+|192\.168\.[0-9.]+|172\.(1[6-9]|2[0-9]|3[01])\.[0-9.]+)$ ]] \
  || fail "API server '$host' is not a local address."
k() { kubectl --context "$context" "$@"; }
kn() { k -n "$ns" "$@"; }

render() { # folder -> manifests with the real image tag
  kubectl kustomize "deploy/k8s/base/$1" \
    | sed -e "s|logistics-tender-demo:local|$image|g" -e "s|name: db-migrate\$|name: db-migrate-$tag|"
}

build_image() {
  local runtime
  runtime="$(k get nodes -o 'jsonpath={.items[0].status.nodeInfo.containerRuntimeVersion}')"
  case "$engine" in
    docker)
      [[ "$context" == rancher-desktop && "$runtime" == docker://* ]] \
        || fail "--engine docker needs Rancher Desktop with the dockerd (moby) engine. This node uses $runtime."
      [ "$build" = no ] || docker build -t "$image" .
      docker image inspect "$image" --format 'Image in cluster engine: {{.Id}}' ;;
    nerdctl)
      [[ "$context" == rancher-desktop && "$runtime" == containerd://* ]] \
        || fail "--engine nerdctl needs Rancher Desktop with the containerd engine. This node uses $runtime."
      [ "$build" = no ] || nerdctl --namespace k8s.io build -t "$image" .
      nerdctl --namespace k8s.io image inspect "$image" --format 'Image in cluster engine: {{.Id}}' ;;
    minikube)
      [[ "$context" == minikube* ]] || fail "--engine minikube needs a Minikube context."
      if [ "$build" = yes ]; then
        docker build -t "$image" .
        # Through a file: "image load NAME" of some Minikube versions fails on Windows because it needs wmic.
        local archive=".image-$tag.tar"
        docker save -o "$archive" "$image"
        minikube --profile "$context" image load "$archive" || { rm -f "$archive"; fail "Minikube could not load the image."; }
        rm -f "$archive"
      fi
      minikube --profile "$context" image ls | grep -F "$image" || fail "The image is not in the Minikube node." ;;
  esac
}

ensure_secret() {
  if kn get secret app-secrets -o name >/dev/null 2>&1; then echo "Secret app-secrets already exists. Kept."; return; fi
  if [ -n "$(kn get pvc -o name)" ]; then
    fail "A database volume exists but its Secret is gone. Restore the Secret, or use reset (deletes all data)."
  fi
  local db_password login_password
  db_password="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
  login_password="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
  # Through stdin, so that the values are not visible in the process list. "create" does not store a copy
  # in an annotation, which "apply" would do.
  kn create -f - <<YAML
apiVersion: v1
kind: Secret
metadata:
  name: app-secrets
stringData:
  POSTGRES_PASSWORD: "$db_password"
  ConnectionStrings__Default: "Host=db;Port=5432;Database=logistics;Username=logistics;Password=$db_password"
  DemoAuth__Password: "$login_password"
YAML
}

run_migration() {
  local job="db-migrate-$tag" state
  state="$(kn get job "$job" --ignore-not-found -o 'jsonpath={.status.conditions[?(@.status=="True")].type}')"
  [[ "$state" != *Failed* ]] || kn delete job "$job" --wait # A failed Job of the same version is replaced.
  render migrate | k apply -f -
  for _ in $(seq 1 100); do
    state="$(kn get job "$job" -o 'jsonpath={.status.conditions[?(@.status=="True")].type}')"
    case "$state" in
      *Complete*) kn logs "job/$job" --tail=20; echo "Migration finished."; return ;;
      *Failed*) break ;;
    esac
    sleep 2
  done
  kn describe job "$job" | tail -n 15 >&2
  kn logs -l "job-name=$job" --tail=50 >&2 || true
  fail "The migration did not finish. The web app was NOT deployed."
}

deploy() {
  [[ "$engine" =~ ^(docker|nerdctl|minikube)$ ]] || fail "--engine docker, nerdctl or minikube is required."
  [ "$build" = yes ] || [ -n "$tag" ] || fail "--skip-build needs --tag."
  tag="${tag:-local-$(date +%Y%m%d%H%M%S)}"
  [[ "$tag" =~ ^[a-z0-9]([a-z0-9-]{0,38}[a-z0-9])?$ ]] || fail "The tag may contain only a-z, 0-9 and '-' (max. 40)."
  image="logistics-tender-demo:$tag"
  printf 'Context:   %s (%s)\nNamespace: %s\nEngine:    %s\nImage:     %s\n' "$context" "$server" "$ns" "$engine" "$image"

  build_image
  k apply -f deploy/k8s/base/infra/namespace.yaml
  ensure_secret
  render infra | k apply -f -
  kn rollout status statefulset/db --timeout=240s
  run_migration
  render web | k apply -f -
  kn rollout status deployment/web --timeout=180s
  echo "Deployed. Next: scripts/k8s.sh forward --context $context"
}

observability() {
  kn get deployment web -o name >/dev/null 2>&1 || fail "Deploy the app first: scripts/k8s.sh deploy --context $context ..."
  if kn get secret grafana-admin -o name >/dev/null 2>&1; then
    echo "Secret grafana-admin already exists. Kept."
  else
    kn create -f - <<YAML
apiVersion: v1
kind: Secret
metadata:
  name: grafana-admin
stringData:
  password: "$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
YAML
  fi
  k apply -k deploy/observability
  for name in otel-collector prometheus jaeger loki grafana; do kn rollout status "deployment/$name" --timeout=240s; done
  # Kept by later "deploy" runs: kubectl apply removes only fields that an earlier apply had set.
  kn set env deployment/web OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317 \
    OTEL_SERVICE_NAME=logistics-tender-demo OTEL_METRIC_EXPORT_INTERVAL=10000
  kn rollout status deployment/web --timeout=180s
  echo "Observability stack running. Next: scripts/k8s.sh grafana --context $context"
}

# Rancher Desktop's kubectl is a launcher that starts the real kubectl as a child process. On Windows, killing
# only the launcher would leave the port open, so end the whole process tree.
stop_forward() {
  if [ -r "/proc/$forward/winpid" ]; then
    taskkill /T /F /PID "$(cat "/proc/$forward/winpid")" >/dev/null 2>&1 || true
  else
    kill "$forward" 2>/dev/null || true
  fi
}

smoke() {
  local output contract ready
  app() { kn exec deployment/web -- dotnet LogisticsTenderDemo.dll smoke "$@"; }
  output="$(app)" || { echo "$output"; exit 1; }
  echo "$output"
  contract="$(printf '%s\n' "$output" | sed -n 's/^SMOKE_CONTRACT_ID=//p' | tr -d '\r')"
  echo "Restarting db and web ..."
  kn rollout restart statefulset/db; kn rollout status statefulset/db --timeout=240s
  kn rollout restart deployment/web; kn rollout status deployment/web --timeout=180s
  app --verify-contract "$contract"

  kubectl --context "$context" -n "$ns" port-forward --address 127.0.0.1 svc/web "$port:8080" >/dev/null &
  forward=$!
  trap stop_forward EXIT
  sleep 3
  kill -0 "$forward" 2>/dev/null || fail "Port-forward stopped. Port $port is probably in use. Try --port."
  ready="$(curl --silent --max-time 15 "http://127.0.0.1:$port/health/ready" || true)"
  [ "$ready" = Healthy ] || fail "Port $port is not answered by this app. Try another one with --port."
  echo "$ready from the host through port-forward"
  echo "KUBERNETES SMOKE PASSED"
}

case "$command" in
  deploy) deploy ;;
  smoke) smoke ;;
  status) kn get pods,svc,pvc,jobs -o wide ;;
  logs) kn logs deployment/web --tail=100 ;;
  observability) observability ;;
  grafana-password) kn get secret grafana-admin -o 'go-template={{index .data "password" | base64decode}}{{"\n"}}' ;;
  grafana)
    echo "Grafana: http://localhost:$port (Ctrl+C stops it). Prometheus and Jaeger: kubectl port-forward svc/prometheus 9090 or svc/jaeger 16686"
    kn port-forward --address 127.0.0.1 svc/grafana "$port:3000" ;;
  password) kn get secret app-secrets -o 'go-template={{index .data "DemoAuth__Password" | base64decode}}{{"\n"}}' ;;
  forward)
    echo "http://localhost:$port (Ctrl+C stops it)"
    trap 'exit 0' INT TERM
    # kubectl ends port-forward when a browser drops a connection abruptly or the pod is replaced. Reconnect then,
    # but give up if it fails immediately (port in use, no pod).
    while true; do
      started=$SECONDS
      kn port-forward --address 127.0.0.1 svc/web "$port:8080" || true
      [ $((SECONDS - started)) -ge 3 ] || fail "Port-forward does not start. Check --port and the status command."
      echo "Connection lost. Reconnecting ..."; sleep 1
    done ;;
  stop)
    kn scale deployment/web statefulset/db --replicas=0
    echo "Stopped. Data and Secret are kept. Start again: deploy --skip-build --tag TAG" ;;
  reset)
    [ "$confirm" = "$ns" ] || fail "This DELETES namespace $ns in '$context' including the database. Add: --confirm $ns"
    k delete namespace "$ns" ;;
  *) sed -n '2,10p' "$0"; exit 2 ;;
esac
