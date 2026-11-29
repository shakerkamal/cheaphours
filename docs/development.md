# Developer guide

Building and testing CheapHours, running the roles from source, running the CI checks locally, the image, keeping the
demo working, and the repository settings only the owner can change. To just run the system, use the
[quick start](../README.md#quick-start); to look around a running system, follow the [walkthrough](walkthrough.md).

## Prerequisites

- .NET SDK 10.0.401 (pinned in `global.json`)
- Docker (Docker Desktop on Windows or macOS) for the local stack and the integration tests; `dotnet test` needs a
  running Docker engine
- Node.js 22 or later, only to run the dashboard's tests (no packages to install)

## Build and test

```sh
dotnet build
dotnet test
node --test "dashboard/test/*.test.mjs"
```

The build treats every warning as an error. Tests run on Microsoft.Testing.Platform (xUnit v3), so one class is
picked with `--filter-class` and one method with `--filter-method`:

```sh
dotnet test --project tests/CheapHours.UnitTests --filter-class "*GreedyPlannerPropertyTests"
dotnet test --project tests/CheapHours.IntegrationTests --filter-class "*CommandFaultTests"
```

The dashboard's logic is tested with Node's built-in test runner.

Restores are locked: every project commits a `packages.lock.json`, and a restore fails on a package with a known
vulnerability. After changing a package version in `Directory.Packages.props`, run `dotnet restore` once and commit
the updated lock files; `dotnet restore --locked-mode` is what CI runs.

## Module boundaries

One host runs every role; the modules below it reference only what the arrows show. Core references nothing, the
providers never reference each other, and the architecture tests (`tests/CheapHours.ArchitectureTests`) fail the
build when that changes.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/modules-dark.svg">
  <img alt="Project references: the Host references every module; Messaging, Planning, Persistence and the providers reference Core; the providers and Persistence reference the provider kit; Core references nothing" src="images/modules-light.svg">
</picture>

<sub>Diagram source: [`docs/diagrams/modules.mmd`](diagrams/modules.mmd)</sub>

## Run the roles from source

The same stack as the quick start, with the three roles on your machine instead of in containers. Everything reaches
them on the same ports (API 5080, gateway 5081), so the [walkthrough](walkthrough.md) works the same either way.

1. **Fill `.env`.** `scripts/demo.sh env` (or `scripts/demo.ps1 env`) creates it from `.env.example` with fresh
   secrets and the hashes the roles need, and starts nothing. An existing `.env` keeps its values; only missing
   entries are added. To fill it by hand instead, `.env.example` shows how to generate each value.

2. **Copy the values the roles need into user secrets.** The roles from source read their secrets from
   `dotnet user-secrets`, not from `.env`. These lines read `.env` and set every key once:

   ```sh
   set -a; . ./.env; set +a
   s() { dotnet user-secrets --project src/CheapHours.Host set "$1" "$2" >/dev/null; }
   s Providers:Ocpp:ChargePoints:0:PasswordHash "$CP_PASSWORD_HASH"
   s ConnectionStrings:RabbitMq "amqp://$RABBITMQ_USER:$RABBITMQ_PASSWORD@localhost:5672/"
   s ApiKeys:Keys:0:Name demo
   s ApiKeys:Keys:0:Hash "$DEMO_API_KEY_HASH"
   s ApiKeys:Keys:0:Owner own_demo
   s ApiKeys:Keys:0:Scopes:0 read
   s ApiKeys:Keys:0:Scopes:1 execute
   s Providers:CarCloud:BaseAddress http://localhost:5090/
   s Providers:CarCloud:TokenEndpoint http://localhost:5090/oauth/token
   s Providers:CarCloud:ClientId cheaphours
   s Providers:CarCloud:ClientSecret "$CARCLOUD_CLIENT_SECRET"
   s Providers:CarCloud:PollInterval 00:00:15
   s Providers:CarCloud:Accounts:0:Owner own_demo
   s Providers:CarCloud:Accounts:0:ExternalAccountId acct_demo
   s Providers:CarCloud:Accounts:0:RefreshToken "$CARCLOUD_SEED_REFRESH_TOKEN"
   s Providers:HeatPumpCloud:SigningSecret "$HEATPUMP_SIGNING_SECRET"
   s Providers:HeatPumpCloud:ExpectedReportInterval 00:00:15
   s Providers:HeatPumpCloud:Accounts:0:Owner own_demo
   s Providers:HeatPumpCloud:Accounts:0:ExternalAccountId acct_demo
   ```

   ```powershell
   $e = @{}; Get-Content .env | Where-Object { $_ -match '^[A-Z0-9_]+=' } | ForEach-Object { $k, $v = $_ -split '=', 2; $e[$k] = $v }
   function s($k, $v) { dotnet user-secrets --project src/CheapHours.Host set $k $v | Out-Null }
   s 'Providers:Ocpp:ChargePoints:0:PasswordHash' $e.CP_PASSWORD_HASH
   s 'ConnectionStrings:RabbitMq' "amqp://$($e.RABBITMQ_USER):$($e.RABBITMQ_PASSWORD)@localhost:5672/"
   s 'ApiKeys:Keys:0:Name' demo; s 'ApiKeys:Keys:0:Hash' $e.DEMO_API_KEY_HASH; s 'ApiKeys:Keys:0:Owner' own_demo
   s 'ApiKeys:Keys:0:Scopes:0' read; s 'ApiKeys:Keys:0:Scopes:1' execute
   s 'Providers:CarCloud:BaseAddress' 'http://localhost:5090/'; s 'Providers:CarCloud:TokenEndpoint' 'http://localhost:5090/oauth/token'
   s 'Providers:CarCloud:ClientId' cheaphours; s 'Providers:CarCloud:ClientSecret' $e.CARCLOUD_CLIENT_SECRET
   s 'Providers:CarCloud:PollInterval' '00:00:15'; s 'Providers:CarCloud:Accounts:0:Owner' own_demo
   s 'Providers:CarCloud:Accounts:0:ExternalAccountId' acct_demo; s 'Providers:CarCloud:Accounts:0:RefreshToken' $e.CARCLOUD_SEED_REFRESH_TOKEN
   s 'Providers:HeatPumpCloud:SigningSecret' $e.HEATPUMP_SIGNING_SECRET; s 'Providers:HeatPumpCloud:ExpectedReportInterval' '00:00:15'
   s 'Providers:HeatPumpCloud:Accounts:0:Owner' own_demo; s 'Providers:HeatPumpCloud:Accounts:0:ExternalAccountId' acct_demo
   ```

   What these settings do:
   - The gateway only ever sees the charger password's hash. The charger simulator logs its own settings when it
     connects, password included, so don't share its container logs. The charger itself (`CP001`, owner `own_demo`,
     11 kW) comes from `appsettings.Development.json`.
   - The API checks the configured keys when it starts and copies them into MongoDB (`apiKeys`); a key can also be
     added there directly, without a restart. Only the hash is stored; the key itself is `DEMO_API_KEY` in `.env`.
   - The worker polls the car cloud only when `Providers:CarCloud` exists. It stores the account on its first start,
     keeps the refresh tokens the simulator rotates, encrypted with ASP.NET Core Data Protection (keys in your user
     profile), and never uses the seed again. `PollInterval` defaults to one minute; 15 seconds makes the demo
     quicker.
   - The gateway accepts heat-pump webhooks only when `Providers:HeatPumpCloud` exists. The simulator posts every 15
     seconds, so the report interval matches; it defaults to one minute.
   - RabbitMQ only reads its account on its first start: after changing `RABBITMQ_PASSWORD`, run
     `docker compose up -d --force-recreate rabbitmq`. The gateway and the worker declare the topology (exchange,
     queues, retries, dead letters) when they start.

3. **Start the stack without the roles** and wait until the services with a health check are healthy (the telemetry
   dashboard has none; it just runs). If the quick start's role containers are running, stop them first, because
   they hold ports 5080 and 5081: `docker compose --profile app stop api gateway worker`.

   ```sh
   docker compose up -d --wait
   ```

4. **Run the gateway, the worker and the API**, each in its own terminal. The charger connects within a few seconds,
   boots and reports `Available`; the worker logs that it holds the polling lease and finds the simulated car on its
   first poll; the gateway logs each accepted heat-pump webhook:

   ```sh
   dotnet run --project src/CheapHours.Host -- --role gateway --urls http://localhost:5081
   dotnet run --project src/CheapHours.Host -- --role worker
   dotnet run --project src/CheapHours.Host -- --role api --urls http://localhost:5080
   ```

   Health: `/health/live` and `/health/ready` on the gateway (MongoDB and RabbitMQ reachable) and on the API (MongoDB
   reachable, keys seeded). In Development the API also serves an interactive reference at `/scalar/v1`.

5. **Export telemetry (optional).** The roles export traces, metrics and logs to the stack's Aspire dashboard
   (<http://localhost:18888>) only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Start them with it to follow a command
   ([walkthrough "Observe a command"](walkthrough.md#observe-a-command)):

   ```sh
   export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
   ```

   ```powershell
   $env:OTEL_EXPORTER_OTLP_ENDPOINT = 'http://localhost:4317'   # in each of the three terminals
   ```

`docker compose down -v` stops everything and deletes the local data.

### Ports open on your network

MongoDB (27017), RabbitMQ (5672, 15672), the simulators (5090, 5091) and the roles (5080, 5081) listen on all
interfaces, whether the roles run in containers or from source. The roles have to: on Linux, the containers reach the
host through the bridge, which cannot reach a port bound to loopback only. The telemetry dashboard (18888, 4317, 4318)
and the owner dashboard (5070) listen on loopback only. The API still needs a key and the gateway the charger's
password, and every secret is a generated local one, but run the stack on a network you trust.

## Keeping the demo working

The quick start runs the roles from the image CI published, pinned in `docker-compose.yml`
(`ghcr.io/shakerkamal/cheaphours:sha-…`, the `app` profile). CI validates that profile on every run
(`docker compose --profile app config`) but does not start it: a code change cannot break the demo, because the demo
does not run the new code until the pin moves.

### Bumping the demo image

When the roles changed and the demo should show it:

1. **Pick the candidate image.** Build it locally, or take the `sha-` tag that `main` published for the commit:

   ```sh
   docker build -f src/CheapHours.Host/Dockerfile -t cheaphours:local .
   ```

2. **Run the demo against it from scratch**, with the price import off so the run does not depend on Energy-Charts:

   ```sh
   CHEAPHOURS_IMAGE=cheaphours:local PRICES_IMPORT_ENABLED=false bash scripts/demo.sh reset
   CHEAPHOURS_IMAGE=cheaphours:local PRICES_IMPORT_ENABLED=false bash scripts/demo.sh
   ```

   ```powershell
   $env:CHEAPHOURS_IMAGE = 'cheaphours:local'; $env:PRICES_IMPORT_ENABLED = 'false'
   scripts/demo.ps1 reset; scripts/demo.ps1
   ```

   It must exit 0. `reset` deletes the demo's data, so the run starts as a visitor's does.

3. **Only then change the default** in `docker-compose.yml` (`${CHEAPHOURS_IMAGE:-ghcr.io/shakerkamal/cheaphours:sha-…}`)
   to the published tag of that commit, and the pin in `AGENTS.md`.

### After changing a demo script

Run step 2 above with each changed script, and check that both scripts still write the same `.env` entries. This
compares them on a throwaway copy, without starting anything (Git Bash or any POSIX shell, with `pwsh`):

```sh
d=$(mktemp -d) && mkdir "$d/scripts" && cp .env.example "$d/" && cp scripts/demo.sh scripts/demo.ps1 "$d/scripts/" && (cd "$d" && bash scripts/demo.sh env >/dev/null && cut -d= -f1 .env | grep '^[A-Z]' | sort > sh.keys && rm .env && pwsh -NoProfile -File scripts/demo.ps1 env >/dev/null && cut -d= -f1 .env | grep '^[A-Z]' | sort | diff sh.keys - && echo "same keys"); rm -rf "$d"
```

`DEMO_WAIT_SECONDS` (default 120) bounds each of the scripts' waits.

## Diagrams

The README's and this guide's diagrams are SVG images rendered from Mermaid sources in [`docs/diagrams/`](diagrams/),
in a light and a dark version (`docs/images/<name>-light.svg`, `<name>-dark.svg`). To change one, edit its `.mmd`,
render, and commit the source and both images together:

```sh
scripts/render-diagrams.sh
```

The script runs the Mermaid CLI's Docker image at a pinned version and digest, with the settings in
`docs/diagrams/mermaid-config.json` (SVG text labels, a system font, a fixed seed so the output is the same on every
run). Running it on an unchanged tree changes nothing. The documentation-link test fails when a source has no image.

## Continuous integration

[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) runs on every pull request to `main`, every push to `main` and
every `v*` tag. Its jobs run in parallel:

| Check | What it does |
|---|---|
| `lint` | actionlint over the workflows, hadolint over every Dockerfile, the compose file validated with `.env.example` (empty secrets filled with throwaway values), with and without the `app` profile |
| `test` | locked and audited restore, Release build with warnings as errors, then the unit, property, architecture, API (with the OpenAPI drift test) and provider contract tests |
| `integration` | the integration tests, the fault tests included, against MongoDB and RabbitMQ that Testcontainers starts on the runner's Docker |
| `dashboard (22)`, `dashboard (24)` | the dashboard's Node tests on Node 22 and 24 |
| `image` | the image built for `linux/amd64`, smoke-checked (`scripts/ci/image-smoke.sh`) and scanned by Trivy, which fails on a high or critical vulnerability that has a fix |
| `publish` | only for `main` and `v*` tags, after every check above: the image built for `linux/amd64` and `linux/arm64`, pushed to GHCR with an SBOM and a signed provenance attestation |

Test results (xUnit TRX) are kept with each run for 14 days. Every action is pinned to a commit SHA, the default token
is read-only, only `publish` may write packages or sign, and no repository secret is needed; `WorkflowPolicyTests`
checks these rules. [`codeql.yml`](../.github/workflows/codeql.yml) scans the C# and JavaScript code on pull requests,
on `main` and weekly, and Dependabot proposes grouped NuGet, Actions and base-image updates weekly. Why images are
published this way: [ADR-010](adr/010-images-built-scanned-and-attested-by-ci.md).

Run the same checks locally (Git Bash or any POSIX shell, Docker running):

```sh
docker run --rm -v "$PWD:/repo" -w /repo rhysd/actionlint:1.7.12 -color
for f in $(git ls-files '*Dockerfile'); do docker run --rm -i hadolint/hadolint:v2.15.1 < "$f"; done
docker build -f src/CheapHours.Host/Dockerfile -t cheaphours:local .
scripts/ci/image-smoke.sh cheaphours:local
```

On Git Bash for Windows, prefix the actionlint line with `MSYS_NO_PATHCONV=1` so the mount path is not rewritten.

### The image

One image runs every role; the role is its argument, and configuration comes from environment variables (the same
keys as the user secrets, with `__` for `:`; `docker-compose.yml`'s `app` profile is a complete example). The API and
the gateway listen on port 8080.

```sh
docker pull ghcr.io/shakerkamal/cheaphours:main
gh attestation verify oci://ghcr.io/shakerkamal/cheaphours:main --owner shakerkamal

docker run --rm -p 5080:8080 \
  -e ConnectionStrings__Mongo="mongodb://host.docker.internal:27017/?directConnection=true" \
  ghcr.io/shakerkamal/cheaphours:main --role api
```

Tags: `sha-<short commit>` for every published commit (pin this one in a deployment), `main` for the newest green
commit on `main`, and `X.Y.Z` and `X.Y` for a tag `vX.Y.Z`. There is no `latest`. The verification names the commit
and the workflow run that built the image. Outside Development the console logs are one JSON object per line, with
the trace and span ids.

## Repository settings (owner)

Some settings cannot live in the repository's files:

- **Branch protection for `main`:** require a pull request and these status checks: `lint`, `test`, `integration`,
  `dashboard (22)`, `dashboard (24)`, `image`, `analyze (csharp)` and `analyze (javascript-typescript)`.
- **Package visibility:** after the first push to `main`, make the GHCR package `cheaphours` public (packages start
  private).
- **About:** the description, the topics and the social preview (the dashboard screenshot,
  `docs/images/dashboard.png`).
