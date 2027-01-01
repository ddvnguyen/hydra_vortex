# Monitoring & Observability

> Extracted from CLAUDE.md to keep the handoff file short. Referenced from
> `CLAUDE.md` `## Monitoring & Observability` and `docs/workflow/06-monitoring.md`.

Prometheus + Loki + Grafana + Promtail run as Quadlet systemd user services
(files in `infra/quadlets/`); Hydra services (Hydra.Core) also run via
podman compose. Grafana at :3000, Prometheus at :9091, Loki at :3100.

## Start everything
```bash
# Install Quadlet files and start all services
bash scripts/start-env.sh

# Or start individual stacks:
bash scripts/start-infra.sh           # infra observability only
bash scripts/start-hydra.sh           # hydra core + hydra-head on RTX
bash scripts/deploy-hydra-head.sh all # deploy hydra-head to both nodes
```

## Key dashboards/metrics endpoints
- Grafana: http://localhost:3000 (anonymous admin)
- Prometheus: http://localhost:9091
- Core metrics: http://localhost:9501/metrics
- Core API metrics: http://localhost:9000/metrics
- llama RTX 5060 Ti metrics: http://localhost:8080/metrics
- llama RTX 3060 metrics: http://localhost:8081/metrics
- Node exporter: http://localhost:9100/metrics
- GPU exporter: http://localhost:9835/metrics
- Hydra Head API: http://localhost:9700/status (5060 Ti),
  http://localhost:9701/status (RTX 3060), http://192.168.122.21:9700/status (P100)

## Logs
Container logs shipped via containerized Promtail → Loki using Docker service
discovery (`docker_sd_configs`). Promtail discovers all containers from the
podman socket and reads k8s-file (CRI-format) logs directly from
`/mnt/containers/overlay-containers/<id>/userdata/ctr.log`.

View in Grafana Explore (Loki datasource) or the Logs panel in the Hydra dashboard.
Filter by `$trace_id` template variable to correlate logs across services.

**Log pipeline:** `k8s-file` → `ctr.log` (CRI) → `docker_sd_configs` →
`relabel_configs` (component/node/container/job) → `cri` parser → Loki.

**P100 logs:** Promtail reads journald for `hydra-head.service` unit, then regex-splits
llama-server lines from hydra-head lines via log pattern detection (see Log Separation
in `docs/hydra-head.md`).

**Prerequisite:** Podman's log driver must be `k8s-file` (set in
`~/.config/containers/containers.conf`) — journald has no file-backed logs for
Promtail to scrape.

## Alerts
Prometheus alerting rules in `infra/prometheus/alerts.yml` — covers service down, high latency, GPU memory/temp, migration issues.

### ctrl-obs alerting (M-1289)
Grafana Unified Alerting is provisioned from `infra/grafana/alerting/` (rules,
contact points, notification policies) with zero extra container. Prometheus rules
live in `infra/prometheus/alerts.yml` (`DiskSpaceLow` threshold `< 0.15` = 85%
used). Loki retention is bounded to 14d (`retention_period: 336h`) via the
compactor in `infra/loki/loki-config.yml`.

**SPOF note:** alerts are hosted on `ctrl-obs` (server-01). A total server-01
outage cannot be reported by this stack; an external dead-man's-switch is left
as a follow-up (out of scope for M-1289).

**Webhook relay (M-1289):** `infra-webhook` reads `MULTICA_ALERT_WEBHOOK_URL` from
`/opt/obs-stack/.env` (mode `600`, never committed) and posts firing/resolved payloads
over the internal Incus bridge (`http://10.10.10.21:8080/api/webhooks/autopilots/<token>`)
to the `ctrl-obs infra alert relay` Multica autopilot (`0fd287b8-be97-42c3-8835-ecea19e81987`),
which relays summaries into the Infrastructure Thread (`M-1237`).

**LAN promtail cutover (gated on M-1267 §7):** flip5-server-03 and mi12s-server-02
promtail configs still push over the tailnet until the server-01 inbound LAN TCP
drop is cleared; tailnet push remains working. Track the blocker on M-1267 §7.

## Agent observability — Arize Phoenix (M-1257)
Arize Phoenix OSS (`arizephoenix/phoenix:version-23.5.0`) runs inside `ctrl-obs`
on server-01 (`10.10.10.30`), SQLite-backed (`phoenix-data` volume, 14-day
retention via `PHOENIX_DEFAULT_RETENTION_POLICY_DAYS=14` set before first DB
init, `mem_limit: 768m` per ADR M-1275 DQ2). Authentication is on
(`PHOENIX_ENABLE_AUTH=true`); secrets live only in `/opt/obs-stack/.env` (mode
`600`).

- **OTLP ingest (tailnet/LAN only):** `100.108.233.103:4317` (gRPC) and
  `:4318` (HTTP) terminate on `obs-otel-collector` (inside `ctrl-obs`), which
  applies `memory_limiter`, `transform/redact_secrets` (strips Bearer / `ghp_` /
  `gho_` / `ghs_` / `github_pat_` / `mat_` / `mul_` / `sk-` tokens of 16+
  characters, truncates attributes to 4096 chars) and `batch`
  before forwarding to Phoenix over the internal `obs-network`. Phoenix HTTP
  (`:6006`) is also reachable on the tailnet via Incus proxy. None of these
  ports are exposed through Cloudflare Tunnel.
- **UI:** `https://phoenix.ddvnguyen.com` is registered as a portal service
  (`10.10.10.30:6006`) and gated by Cloudflare Access (wildcard
  `*.ddvnguyen.com` app, Pocket ID IdP). Phoenix project for all agent spans:
  `mmx` (`openinference.project.name=mmx`). Trace deep-link:
  `https://phoenix.ddvnguyen.com/redirects/traces/<32-hex-trace-id>`.
- **Grafana/Loki deep-links:** the Loki datasource carries derived fields
  `mmx_trace` (32-hex trace id in log lines) and `trace_id` (structured
  metadata label) linking to the Phoenix redirect route.
- **Eval sync (planned, not yet implemented):** `mmx_run_score` rows are to be
  pushed as Phoenix `CODE` annotations (`mmx.raw_score`, `mmx.harness_lift`,
  `mmx.identity_score`, `mmx.digest_bypass_ok`) keyed by the root span id
  (M-1257 Phase 2).

## Dashboard panels
1. Service Metrics: request rate, sessions, store ops, bytes, cache hit rate, migrations
2. KV Save/Restore Performance: save/restore p50/p95 duration
3. Host & GPU: utilization, memory, temperature, power, CPU, RAM
4. llama-server: tokens/s, requests processing, KV cache usage
5. Service Health: up/down table, llama health per node, worker slot status
6. Logs: all service logs with trace_id filter
