# ADR 0001: k3d (k3s in Docker) on the NAS

Status: accepted 2026-12-16. Issue: #256. Part of [#177](https://github.com/Haiethan1/ValorantApp/issues/177) and the [k8s architecture plan](../plans/k8s-architecture.md).

## Context
Prod runs in Docker on a UGREEN NAS (UGOS, Debian 12 userland, kernel 6.18, x86-64, 12 cores, 38 GB RAM, cgroup v2, Docker 29, overlay2)
next to TeslaMate and other stacks. We want a single-node Kubernetes cluster for the bot, for the learning and for the outbox, split
and probe work in the plan. Options: k3s on the host, k3d (k3s inside Docker containers), or full Kubernetes (kubeadm and similar).

## Checked on the NAS (2026-12-16, read-only commands run by the owner)
- Privileged containers work (`docker run --privileged`), which k3d needs.
- cgroup v2, `overlay`, `veth`, `nf_conntrack` and `nf_tables` are present. `ip_forward` is on.
- `br_netfilter` was **not loaded** (no `/proc/sys/net/bridge/`), but the module ships with the kernel and `modprobe br_netfilter` loads it.
  Without it pod-to-service traffic on one node fails. It has to be loaded at boot (runbook, #260).
- Host ports 80 and 443 (UGOS), 3000 (TeslaMate Grafana), 3001, 3002 (our Grafana), 4000, 4318 are taken. The cluster must not publish them.
- The login user is not in the `docker` group; Docker is used with `sudo`. A `docker` group exists and is empty.
- UGOS ACLs deny UID 1654 on the data folder (see compose.yaml `VALORANTAPP_USER`), so the pod runs as the NAS user, not the image default.

## Options
| | k3s on the host | **k3d** | full k8s |
|---|---|---|---|
| Install footprint | systemd service, iptables and CNI rules on a vendor OS | containers only | heavy, many components |
| Risk to TeslaMate and other stacks | host networking changes | isolated in Docker networks | high |
| Undo | uninstall script, residue possible | `k3d cluster delete` | painful |
| Cluster as code | partial | one YAML file | many files |
| Same Kubernetes API as k3s | yes | yes | yes |
| Survives a UGOS update | may be wiped | Docker data stays | may be wiped |

## Decision
Use **k3d** with one server node. Defined in git (`deploy/k3d/`), rehearsed on the dev PC first with the dev bot (#259), then created on the NAS.
Everything the cluster runs is plain Kubernetes, so moving to k3s on the host later changes only the node, not the manifests.

## Consequences
- Needs `br_netfilter` loaded on the host, at boot. Loading it makes traffic on bridged networks traverse iptables, which may change behaviour for the other
  containers on the host; check TeslaMate and the monitoring stack after the cutover.
- SQLite sits behind two bind-mounts (NAS folder, k3d node, pod). Must stay on a local disk, with `runAsUser` set to the NAS UID from `VALORANTAPP_USER`.
- The cluster only returns after a NAS reboot if its containers restart. k3d sets a restart policy; verify in the rehearsal and the cutover.
- Traefik and the service load balancer are disabled (no inbound HTTP for the bot, ports are taken anyway).
- kubectl and k3d run with `sudo` on the NAS unless the user is added to the `docker` group (optional).
- Not covered: Cilium or Calico are not needed because `br_netfilter` loads. Revisit only if it stops loading.
