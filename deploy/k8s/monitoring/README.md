# Cluster Monitoring (kube-prometheus-stack)

Prometheus, Alertmanager, Grafana, `kube-state-metrics`, and `node-exporter` for the single-node k3d cluster on the NAS.

> **Important:** The Compose stack in [`monitoring/`](../../../monitoring/) can't scrape the bot now that it runs in k3d, so install this: until then prod has no working bot alerts (stop the Compose stack to silence its false `BotDown`). It can't report the NAS itself being down; a dead-man's-switch alert (`Watchdog`) routed to an external receiver is planned as a follow-up.

## Files
- [`values.yaml`](values.yaml) — `kube-prometheus-stack` Helm values sized for a single small node (15d retention, minimal `node-exporter` collectors, Grafana over HTTPS on a NodePort, Discord webhook via Secret).
- [`podmonitor.yaml`](podmonitor.yaml) — cluster Prometheus scrapes port `9464` (`/metrics`) on pods with `app=bot` in namespace `shamebot` (relabels `job="valorantapp"`).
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
# create the grafana-tls secret too (see "Certificate" below)
kubectl -n monitoring create secret generic alertmanager-discord-webhook --from-literal=webhook-url=<discord-webhook-url>
helm install kube-prometheus-stack prometheus-community/kube-prometheus-stack --namespace monitoring -f deploy/k8s/monitoring/values.yaml
kubectl apply -k deploy/k8s/monitoring
```

## Access Grafana

`https://<nas-lan-ip>:3003` from the home network, as `admin` with `<grafana-admin-password>`. The certificate is self-signed, so so browsers warn about it.
The port listens on every IPv4 interface of the NAS, VPN interfaces included, and Docker-published ports skip the host firewall. Anyone who reaches the NAS reaches the login page: use a strong password and never forward this port on the router.

### Certificate (once, before `helm install` or `helm upgrade`)

On the NAS, one command per line:

```bash
cd "$(mktemp -d)"
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=shamebot-grafana" -addext "subjectAltName=IP:<nas-lan-ip>" -keyout tls.key -out tls.crt
kubectl -n monitoring create secret tls grafana-tls --cert=tls.crt --key=tls.key
rm tls.key tls.crt
cd -
```

### Upgrade an existing install

Create the certificate secret first: without it the new Grafana pod never starts. Keep the chart version that is already installed: in the `CHART` column of the first command, it is the number after `kube-prometheus-stack-` (such as `96.5.0`). From `<nas-app-dir>`:

```bash
helm list -n monitoring
helm repo update
helm upgrade kube-prometheus-stack prometheus-community/kube-prometheus-stack -n monitoring --version <installed-chart-version> -f deploy/k8s/monitoring/values.yaml
kubectl -n monitoring rollout status deploy/kube-prometheus-stack-grafana
```

### Publish the port (once, on a cluster created before this)

`create-nas.sh` does this for new clusters. It restarts the cluster's load balancer, so `kubectl` is unavailable for a moment:

```bash
sudo "$(command -v k3d)" cluster edit shamebot --port-add "0.0.0.0:3003:30300@loadbalancer"
```

`k3d cluster edit` replaces the load balancer container and drops its pinned IP, so re-run `bash deploy/k3d/pin-ips.sh shamebot` afterwards.

The bot keeps running during this. If it sits at `Starting new node` for more than a few minutes, stop it (Ctrl+C) and put the old load balancer back.
Run these only if `sudo docker ps -a --filter name=serverlb` shows a container named `k3d-shamebot-serverlb-<suffix>` (the old one). Without it, removing the load balancer would leave nothing to restore:

```bash
sudo docker rm -f k3d-shamebot-serverlb
sudo docker rename k3d-shamebot-serverlb-<suffix> k3d-shamebot-serverlb
sudo docker start k3d-shamebot-serverlb
```
