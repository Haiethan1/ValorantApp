# Cluster Monitoring (kube-prometheus-stack)

Prometheus, Alertmanager, Grafana, `kube-state-metrics`, and `node-exporter` for the single-node k3d cluster on the NAS.

> **Important:** Keep the Docker Compose monitoring stack in [`monitoring/`](../../../monitoring/) running until the cluster alerts are tested and verified. The alerting stack must not depend solely on the cluster it watches; a dead-man's-switch alert (`Watchdog`) routed to an external receiver is planned as a follow-up.

## Files
- [`values.yaml`](values.yaml) — `kube-prometheus-stack` Helm values sized for a single small node (15d retention, minimal `node-exporter` collectors, ClusterIP-only Grafana, Discord webhook via Secret).
- [`podmonitor.yaml`](podmonitor.yaml) — cluster Prometheus scrapes port `9464` (`/metrics`) on pods with `app=bot` in namespace `shamebot` (relabels `job="valorantapp"`). The NAS compose Prometheus keeps running until in-cluster alerts are tested.
- [`prometheusrule.yaml`](prometheusrule.yaml) — existing bot alert rules from `monitoring/grafana/provisioning/alerting/rules.yml` plus pod restart loop, probe failure, node filesystem space low (<15% free), and CronJob alerts.
- [`dashboard-configmap.yaml`](dashboard-configmap.yaml) — `Shamebot` and `Kubernetes` Grafana dashboards (ConfigMap labelled `grafana_dashboard: "1"`); the chart's bundled dashboards are off.
- [`kustomization.yaml`](kustomization.yaml) — applies the PodMonitor, PrometheusRule, and dashboard ConfigMap.

## Install

Run each command one per line from the repo root (or adjust paths to `deploy/k8s/monitoring/`):

```bash
helm repo add prometheus-community https://prometheus-community.github.io/helm-charts
helm repo update
kubectl create namespace monitoring
kubectl -n monitoring create secret generic grafana-admin --from-literal=admin-user=admin --from-literal=admin-password=<grafana-admin-password>
kubectl -n monitoring create secret generic alertmanager-discord-webhook --from-literal=webhook-url=<discord-webhook-url>
helm install kube-prometheus-stack prometheus-community/kube-prometheus-stack --namespace monitoring -f deploy/k8s/monitoring/values.yaml
kubectl apply -k deploy/k8s/monitoring
```

## Access Grafana

Grafana is `ClusterIP`-only with no Ingress or host port binding (port `3002` is used by the Compose Grafana). Forward locally when needed:

```bash
kubectl -n monitoring port-forward svc/kube-prometheus-stack-grafana 3003:80
```

Then open `http://localhost:3003` and log in as `admin` with `<grafana-admin-password>`.
