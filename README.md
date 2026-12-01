# CheapHours

[![CI](https://github.com/shakerkamal/cheaphours/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/shakerkamal/cheaphours/actions/workflows/ci.yml)
[![CodeQL](https://github.com/shakerkamal/cheaphours/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/shakerkamal/cheaphours/actions/workflows/codeql.yml)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)

A .NET 10 backend that connects energy devices from different vendors behind one device model and charges an
electric car in the cheapest 15-minute slots before the driver leaves. It speaks OCPP 1.6J to a wallbox, polls a car
maker's cloud over OAuth 2.0, takes signed webhooks from a heat-pump cloud, imports real German day-ahead prices, and
sends commands that are never lost and never applied twice. Everything that would need hardware is simulated, so the
whole system runs on a laptop with one command.

![The owner dashboard: the wallbox, the car and the heat pump, today's prices, and a goal's charging plan on them](docs/images/dashboard.png)

<!-- Demo video: link it here once recorded. -->

## Why it is interesting

- **Commands are never lost or applied twice.** A command is stored with its outbox entry in one MongoDB
  transaction, carries an idempotency key to the device, and counts as done only when the device's own report shows
  it. A command without confirmation is reconciled against the device's state.
  [ADR-004](docs/adr/004-own-outbox-and-inbox.md) · [reliability catalogue](docs/reliability.md) ·
  [fault tests](tests/CheapHours.IntegrationTests/Faults/CommandFaultTests.cs) that stop the worker, the broker and
  the charger mid-command.
- **Three integration styles behind one device model.** A wallbox that pushes over a WebSocket, a car cloud that is
  polled with rotating refresh tokens and rate limits, and a heat-pump cloud that calls signed webhooks, all through
  one adapter kit with per-vendor resilience. Every provider must pass one
  [shared contract suite](src/CheapHours.Providers.Kit.Testing/ProviderContractTests.cs) ·
  [ADR-001](docs/adr/001-modular-monolith.md) · [ADR-006](docs/adr/006-ocpp-16j-smart-charging-messages.md).
- **Cheapest-slot planning on real prices.** A greedy planner over the day-ahead market's 15-minute slots, counted in
  UTC so daylight-saving nights work, with
  [property tests](tests/CheapHours.UnitTests/Planning/GreedyPlannerPropertyTests.cs) across both 2026 clock changes
  and a [golden test](tests/CheapHours.UnitTests/Prices/GoldenPlanTests.cs) on recorded prices ·
  [ADR-005](docs/adr/005-greedy-cheapest-slot-planner.md).
- **One trace per command.** From the API call through the outbox, the broker, the gateway and the OCPP call to the
  charger's confirmation, with bounded metric tags ·
  [ADR-009](docs/adr/009-opentelemetry-and-trace-propagation.md) ·
  [trace tests](tests/CheapHours.IntegrationTests/Observability/CommandTraceTests.cs).
- **A supply chain that is pinned, scanned and attested.** Actions pinned to commit SHAs, a read-only default token,
  one non-root image scanned by Trivy before it is published with an SBOM and a signed provenance attestation ·
  [ADR-010](docs/adr/010-images-built-scanned-and-attested-by-ci.md) ·
  [policy tests](tests/CheapHours.ArchitectureTests/WorkflowPolicyTests.cs).
- **Module boundaries enforced by tests.** Core references nothing, providers never reference each other, and no
  vendor name leaks into the core · [architecture tests](tests/CheapHours.ArchitectureTests/ModuleReferenceTests.cs).

## Quick start

You need Docker (Docker Desktop, or Docker Engine with Compose v2) and a few GB of disk for the images. On Linux,
macOS or Git Bash:

```sh
git clone https://github.com/shakerkamal/cheaphours.git
cd cheaphours
scripts/demo.sh
```

On Windows in PowerShell, run `pwsh -File scripts/demo.ps1` (or, in Windows PowerShell 5.1,
`powershell -ExecutionPolicy Bypass -File scripts\demo.ps1`) instead of the last line.

The script writes a git-ignored `.env` with fresh local secrets and a demo API key, starts the whole system (the first
run downloads and builds images for a few minutes), waits until the API lists the simulated wallbox, car and heat
pump, and prints the key. The roles run from the [image CI published](docs/development.md#the-image), pinned to one
commit.

| What | Where |
|---|---|
| Owner dashboard | <http://localhost:5070>, with the demo key the script printed |
| Public API | <http://localhost:5080/v1>, described by the [OpenAPI contract](docs/api/openapi.v1.json) |
| Traces, metrics and logs (Aspire) | <http://localhost:18888> |
| RabbitMQ management | <http://localhost:15672> (user `cheaphours`, password in `.env`) |

**Try it:**

1. Open the owner dashboard and paste the key.
2. Set a goal: the car, the wallbox, a target charge and a departure. The plan picks the cheapest slots before it.
3. Confirm the plan, then watch its start and stop commands go from `Pending` to `Confirmed` as they fall due.
4. In Aspire, open a command's trace: one request crosses the API, the worker, the broker and the gateway.

The [walkthrough](docs/walkthrough.md) goes further: charging sessions, a redelivered webhook dropped as a duplicate,
a revoked vendor account, a simulator restarted mid-command. `scripts/demo.sh down` stops the system and keeps its
data; `scripts/demo.sh reset` deletes the data too.

## Architecture

One .NET executable runs as three roles ([ADR-001](docs/adr/001-modular-monolith.md)). The `api` serves the public
REST API. The `gateway` holds the wallboxes' WebSocket connections and receives vendor webhooks. The `worker` polls
vendor clouds, stores telemetry, imports prices, plans goals and dispatches commands. They share MongoDB and talk
through RabbitMQ, and a command reaches a wallbox through the gateway replica that holds its connection
([ADR-008](docs/adr/008-gateway-command-routing.md)).

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/system-dark.svg">
  <img alt="The API clients call the api role; the gateway role talks to the wallbox and the heat-pump cloud; the worker polls the car cloud and Energy-Charts; all three roles use MongoDB, the gateway and the worker use RabbitMQ, and all export to the Aspire dashboard" src="docs/images/system-light.svg">
</picture>

<sub>Diagram source: [`docs/diagrams/system.mmd`](docs/diagrams/system.mmd)</sub>

**A planned charge command.** Confirming a plan stores its commands and their outbox entries in one transaction. The
worker publishes each when it is due, the gateway sends it to the wallbox, and the command is confirmed only by the
wallbox's own report. Without one within 60 seconds, the worker reconciles: it confirms from the device's state,
resends with the same key, or gives up into a dead-letter state.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/command-flow-dark.svg">
  <img alt="Sequence: the owner confirms a plan; the api stores the plan, commands and outbox entries in one transaction and answers 202; the worker relays the outbox to RabbitMQ, claims the command and routes it to the gateway's queue; the gateway sends RemoteStartTransaction to the wallbox, which accepts and later reports Charging; the worker marks the command Confirmed" src="docs/images/command-flow-light.svg">
</picture>

<sub>Diagram source: [`docs/diagrams/command-flow.mmd`](docs/diagrams/command-flow.mmd)</sub>

<!-- **The command lifecycle.** Eight states, changed only through one transition table in the core, so a duplicate or late
event is dropped instead of corrupting a command.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/command-states-dark.svg">
  <img alt="State machine: Pending to Published or Cancelled; Published to Sent, Rejected, DeadLettered, Cancelled or back to Published on a retry; Sent to Confirmed, Rejected or Reconciling; Reconciling to Confirmed, DeadLettered or back to Published on a resend" src="docs/images/command-states-light.svg">
</picture>

<sub>Diagram source: [`docs/diagrams/command-states.mmd`](docs/diagrams/command-states.mmd)</sub> -->

## Tech stack

| Area | Choice |
|---|---|
| Runtime | .NET 10, ASP.NET Core minimal APIs, one host with three roles |
| Storage | MongoDB 8: a time-series collection for telemetry, transactions for plans and commands |
| Messaging | RabbitMQ 4: quorum queues, delay and dead-letter queues, an own outbox and inbox |
| Devices | OCPP 1.6J over WebSocket, OAuth 2.0 with rotating refresh tokens, HMAC-signed webhooks |
| Resilience | `Microsoft.Extensions.Http.Resilience` (Polly): timeouts, jittered retries, a circuit breaker per vendor |
| Observability | OpenTelemetry traces, metrics and logs over OTLP; the Aspire dashboard locally |
| Testing | xUnit v3, FsCheck, ArchUnitNET, Testcontainers, WireMock.Net, Node's test runner |
| Delivery | Docker (chiseled, non-root), GitHub Actions, GHCR with an SBOM and provenance attestation, CodeQL, Dependabot |
| Dashboard | Static HTML and ES modules on the public API, no build step and no packages |

## Repository layout

```
src/CheapHours.Core            domain model and the command state machine; references nothing
src/CheapHours.Planning        the greedy planner (pure)
src/CheapHours.Persistence     MongoDB stores, the outbox, the inbox
src/CheapHours.Messaging       RabbitMQ topology, confirmed publisher, batching consumer
src/CheapHours.Providers.*     the adapter kit, its contract suite, and the OCPP, car-cloud and heat-pump providers
src/CheapHours.Host            the single entry point: --role api | gateway | worker
simulators/                    the car-cloud and heat-pump-cloud simulators
dashboard/                     the owner dashboard and its tests
tests/                         unit, architecture, API, contract and integration tests
docs/                          ADRs, the reliability catalogue, the OpenAPI contract, the guides, the diagrams
scripts/                       the demo, the diagram renderer, the CI image checks
```

## Testing and quality

- **Unit and property tests** (FsCheck) for the planner and the command state machine, written test-first.
- **Architecture tests** keep the module boundaries, the CI workflow policy and these documents' links honest.
- **API tests** against a committed OpenAPI snapshot, which fails on any unplanned contract change.
- **Provider contract tests**: one suite every provider passes, proven against deliberately broken providers.
- **Integration tests** against real MongoDB and RabbitMQ in Testcontainers, with a real gateway on Kestrel and real
  WebSocket chargers, including fault tests that stop the broker, the worker and the charger mid-command. Every row of
  the reliability table maps to a test in [`docs/reliability.md`](docs/reliability.md), and a test fails when one goes
  missing.

```sh
dotnet test                              # everything; the integration tests need Docker
node --test "dashboard/test/*.test.mjs"  # the dashboard's logic
```

CI runs all of it on every pull request, lints the workflows, Dockerfiles and compose file, and builds, smoke-checks
and scans the image; only `main` and version tags publish it. The [developer guide](docs/development.md) covers
building, running the roles from source, and running each CI check locally.

## Scope

Deliberately left out, because the problem does not need it: a microservice per provider (the roles are a modular
monolith), full OCPP 2.0.1, certification and firmware updates, optimisation solvers and price forecasting, Kafka and
event sourcing, sharding or a second database, a service mesh or multi-region setup, a full identity provider (API
keys per client instead), and a polished front end.

Still to build: a Helm chart for Kubernetes that deploys the published image, a k6 load test, and the CheapHours
Assistant, an MCP server in its own repository that lets an AI agent use the public API, with every action that
changes a device confirmed by the user. [AGENTS.md](AGENTS.md) tracks what is built and what is left.

## Documentation

- [Developer guide](docs/development.md): build, test, run the roles from source, CI, the image, keeping the demo
  working
- [Walkthrough](docs/walkthrough.md): a guided tour of the running system
- [Decision records](docs/adr/README.md): why it is built this way, and what was rejected
- [Reliability catalogue](docs/reliability.md): every failure case and the test that proves it
- [OpenAPI contract](docs/api/openapi.v1.json): the committed `/v1` contract. It only grows by additions, which can
  include new enum members (such as the plan status `Cancelled`), so clients should accept enum names they do not know
- [AGENTS.md](AGENTS.md): how AI coding agents (Claude Code) work in this repository, its conventions and boundaries

## Licence and data

The code is under the [MIT licence](LICENSE). Two kinds of third-party material keep their own licences:

- The OCPP 1.6 JSON schemas in `src/CheapHours.Providers.Ocpp/Schemas/v16/` are © Open Charge Alliance, licensed
  CC BY-ND 4.0, and kept unchanged ([notice](src/CheapHours.Providers.Ocpp/Schemas/v16/NOTICE.md)).
- Price data: [Energy-Charts](https://api.energy-charts.info/), Fraunhofer ISE, licensed CC BY 4.0 (from
  Bundesnetzagentur | SMARD.de). The recorded responses in `tests/CheapHours.UnitTests/Prices/Fixtures/` are kept
  unchanged, with their `license_info`.
