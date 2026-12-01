# Walkthrough

A guided tour of the running system: the wallbox, the car and the heat pump, today's prices, a charging goal and its
plan, the commands that carry it out, their traces, and the owner dashboard. It starts from a running system, either
from the [quick start](../README.md#quick-start) (the roles in containers) or from the
[developer guide](development.md#run-the-roles-from-source) (the roles from source). Every command below works for both.

The bash lines need `curl`; the PowerShell lines are for PowerShell 7.

## Before you start

Run the commands from the repository's root. Read the demo key from `.env` into `$k`:

```sh
k=$(grep '^DEMO_API_KEY=' .env | cut -d= -f2)
```

```powershell
$k = ((Get-Content .env) -match '^DEMO_API_KEY=')[0].Split('=', 2)[1]
```

Where a step mentions a role's logs: with the roles in containers they are `docker compose logs -f api`, `gateway` or
`worker` (one JSON object per line); from source they are in the role's terminal.

## Charge at the wallbox

Start a charging session on the simulated wallbox. It then sends meter values every 15 seconds, which the gateway
publishes and the worker stores:

```sh
docker compose exec ocpp-simulator npx tsx admin/v16/Transaction/startTransaction.ts
docker compose exec ocpp-simulator npx tsx admin/v16/StatusNotification/charging.ts
docker compose exec mongo mongosh cheaphours --quiet --eval 'db.telemetry.find().sort({ts: -1}).limit(3)'
docker compose exec mongo mongosh cheaphours --quiet --eval 'db.devices.findOne({providerId: "ocpp"}, {lastReading: 1})'
docker compose exec -e METER_STOP=30000 ocpp-simulator npx tsx admin/v16/Transaction/stopTransaction.ts
```

The simulator does not report `Charging` by itself when a session starts, so the second command sends that status.
The stop command reports the final meter value in Wh (`METER_STOP`, 2000 when not set).

## Read it through the API

The device list shows the wallbox (`Charger`), the car (`Vehicle`) and the heat pump (`HeatPump`) with their status
and last reading. A device's telemetry comes in 15-minute buckets (`from` and `to` in UTC, at most 31 days):

```sh
curl -s -H "X-Api-Key: $k" http://localhost:5080/v1/devices
curl -s -H "X-Api-Key: $k" "http://localhost:5080/v1/devices/<id>/telemetry?from=$(date -u -d '-1 hour' +%FT%TZ)&to=$(date -u +%FT%TZ)"
```

```powershell
curl.exe -s -H "X-Api-Key: $k" http://localhost:5080/v1/devices
$to = [DateTime]::UtcNow; curl.exe -s -H "X-Api-Key: $k" "http://localhost:5080/v1/devices/<id>/telemetry?from=$($to.AddHours(-1).ToString('s'))Z&to=$($to.ToString('s'))Z"
```

A wallbox that stops reporting for more than three heartbeat intervals is shown as `Offline`, even if no gateway is
left to record it.

## Charge the car

The car (`Vehicle`, with `batteryCapacityWh`) comes from the simulated car maker's cloud, which the worker polls every
15 seconds. Plug it in and start a session through the simulator's admin endpoints, which act as the car's own app;
its state of charge and session energy then rise at 11 kW:

```sh
curl -s -X POST http://localhost:5090/admin/vehicles/veh_1/plug-in
curl -s -X POST http://localhost:5090/admin/vehicles/veh_1/start
curl -s -H "X-Api-Key: $k" http://localhost:5080/v1/devices
```

Its telemetry, read like the wallbox's, shows the energy and the last state of charge per 15-minute bucket.
`POST /admin/vehicles/veh_1/unplug` ends the session.

## Watch the heat pump

The heat pump (`HeatPump`, made by Kaltwerk) comes from the simulated heat-pump cloud, which posts a signed webhook
to the gateway every 15 seconds; it heats at 3 kW. Its telemetry, read like the wallbox's, shows the energy per
15-minute bucket from its lifetime meter. The simulator's admin endpoints change its mode (`Heating`, `HotWater`,
`Defrost`, `Standby`, `Fault`), list recent deliveries, and redeliver its last event:

```sh
curl -s -X POST http://localhost:5091/admin/heat-pumps/hp_1/mode/Standby
curl -s http://localhost:5091/admin/deliveries
curl -s -X POST http://localhost:5091/admin/heat-pumps/hp_1/redeliver
docker compose exec mongo mongosh cheaphours --quiet --eval 'db.telemetry.aggregate([{$match: {"meta.providerId": "heatpumpcloud"}}, {$group: {_id: "$ts", n: {$sum: 1}}}, {$match: {n: {$gt: 1}}}]).toArray()'
```

The redelivery is signed again but has the same body, so its reading has the same time and its telemetry message the
same id: the gateway answers `202`, and the worker's inbox drops the duplicate. The last command lists heat-pump
readings stored twice for one time, and prints `[]`.

A webhook with a wrong signature is refused with `401` before its body is read:

```sh
curl -s -o /dev/null -w "%{http_code}\n" -X POST http://localhost:5081/webhooks/heatpumpcloud/acct_demo \
  -H "Content-Type: application/json" \
  -H "HeatPump-Signature: t=$(date +%s),v1=0000000000000000000000000000000000000000000000000000000000000000" \
  -d '{}'
```

```powershell
curl.exe -s -o NUL -w "%{http_code}\n" -X POST http://localhost:5081/webhooks/heatpumpcloud/acct_demo -H "Content-Type: application/json" -H "HeatPump-Signature: t=$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds()),v1=$('0' * 64)" -d '{}'
```

`POST /admin/heat-pumps/hp_1/remove` sends `device.deleted`: the heat pump is shown `Offline` and kept with its
telemetry.

## See today's prices

The worker imports day-ahead prices for `DE-LU` from Energy-Charts when it starts (no key needed), then hourly;
tomorrow's arrive from about 13:00 Berlin time. Ask for today's Berlin day, which has 96 slots (92 or 100 on the
daylight-saving days). The bash lines need GNU `date` with time-zone data (Linux); Git Bash on Windows has none and
silently uses UTC, so use the PowerShell lines there:

```sh
day=$(TZ=Europe/Berlin date +%F)
from=$(date -u -d "TZ=\"Europe/Berlin\" $day 00:00" +%FT%TZ)
to=$(date -u -d "TZ=\"Europe/Berlin\" $day 00:00 +1 day" +%FT%TZ)
curl -s -H "X-Api-Key: $k" "http://localhost:5080/v1/prices?zone=DE-LU&from=$from&to=$to&limit=200"
```

```powershell
$tz = [TimeZoneInfo]::FindSystemTimeZoneById('W. Europe Standard Time')
$day = [TimeZoneInfo]::ConvertTime([DateTimeOffset]::UtcNow, $tz).Date
$from = [TimeZoneInfo]::ConvertTimeToUtc($day, $tz).ToString('s') + 'Z'
$to = [TimeZoneInfo]::ConvertTimeToUtc($day.AddDays(1), $tz).ToString('s') + 'Z'
curl.exe -s -H "X-Api-Key: $k" "http://localhost:5080/v1/prices?zone=DE-LU&from=$from&to=$to&limit=200"
```

With `PRICES_IMPORT_ENABLED=false` the worker imports nothing, and the list is empty.

## Set a goal and read its plan

Take the car's and the wallbox's ids from the device list, and pick a target above the car's current charge and a
departure within 48 hours. The answer is `201` with a draft plan: the cheapest 15-minute slots before the departure
minus 30 minutes, what they cost, what charging straight away would cost, and when the draft expires (10 minutes).
Repeating the request with the same `Idempotency-Key` returns the same answer; `PATCH` changes the goal and makes a
new draft version:

```sh
car=dev_...; wallbox=dev_...
departure=$(date -u -d 'tomorrow 06:00' +%FT%TZ)
curl -s -X POST http://localhost:5080/v1/goals -H "X-Api-Key: $k" -H "Content-Type: application/json" \
  -H "Idempotency-Key: demo-goal-1" \
  -d "{\"vehicleDeviceId\":\"$car\",\"chargerDeviceId\":\"$wallbox\",\"targetSocPercent\":90,\"departureAt\":\"$departure\"}"
curl -s -H "X-Api-Key: $k" http://localhost:5080/v1/goals/<goal id>/plan
curl -s -X PATCH http://localhost:5080/v1/goals/<goal id> -H "X-Api-Key: $k" -H "Content-Type: application/json" -d '{"targetSocPercent":95}'
```

```powershell
$car = 'dev_...'; $wallbox = 'dev_...'
$departure = [DateTime]::UtcNow.Date.AddDays(1).AddHours(6).ToString('s') + 'Z'
$body = @{ vehicleDeviceId = $car; chargerDeviceId = $wallbox; targetSocPercent = 90; departureAt = $departure } | ConvertTo-Json -Compress
Invoke-RestMethod -Method Post http://localhost:5080/v1/goals -Headers @{ 'X-Api-Key' = $k; 'Idempotency-Key' = 'demo-goal-1' } -ContentType 'application/json' -Body $body
Invoke-RestMethod http://localhost:5080/v1/goals/<goal id>/plan -Headers @{ 'X-Api-Key' = $k }
```

A goal set before tomorrow's prices are published charges in the slots that have a price; when the worker announces
tomorrow's prices, it re-plans the goal into the cheaper night as a new version. `GET /v1/savings?from=...&to=...`
counts confirmed plans only, so it shows zeros until a plan is confirmed.

## Confirm the plan and follow its commands

Confirming the draft (a key with the `execute` scope, which the demo key has) answers `202` with the confirmed plan
and one start and one stop per run of slots, each `Pending` and due at its slot. Follow a command at
`/v1/commands/{id}`: the worker publishes it when it is due, sends it to the wallbox through the gateway, and marks it
`Confirmed` only when the wallbox reports the new state. A command can also go straight to a device:

```sh
curl -s -X POST http://localhost:5080/v1/plans/<plan id>/confirm -H "X-Api-Key: $k" -H "Idempotency-Key: demo-confirm-1"
curl -s -H "X-Api-Key: $k" http://localhost:5080/v1/commands/<command id>
curl -s -X POST http://localhost:5080/v1/devices/$wallbox/commands -H "X-Api-Key: $k" -H "Content-Type: application/json" \
  -H "Idempotency-Key: demo-start-1" -d '{"type":"StartCharging"}'
```

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/v1/plans/<plan id>/confirm -Headers @{ 'X-Api-Key' = $k; 'Idempotency-Key' = 'demo-confirm-1' }
Invoke-RestMethod http://localhost:5080/v1/commands/<command id> -Headers @{ 'X-Api-Key' = $k }
Invoke-RestMethod -Method Post "http://localhost:5080/v1/devices/$wallbox/commands" -Headers @{ 'X-Api-Key' = $k; 'Idempotency-Key' = 'demo-start-1' } -ContentType 'application/json' -Body '{"type":"StartCharging"}'
```

The direct start becomes `Sent` once the wallbox accepts the remote start, and `Confirmed` a moment later: on a remote
start the simulator starts a transaction and reports `Charging` by itself (unlike the admin script in
[Charge at the wallbox](#charge-at-the-wallbox)). Restarting the simulator mid-command
(`docker compose restart ocpp-simulator`) still ends with one session: the simulator comes back `Available` without
its transaction, and after 60 seconds without confirmation the worker reads that state and resends with the same key;
the gateway never starts a second session for a wallbox that is charging. The pinned simulator accepts
`SetPowerLimit` without changing its power, so a power limit below its simulated power is never confirmed and is
dead-lettered after reconciling; plans never use power limits. [`reliability.md`](reliability.md) maps every failure
case to the test that proves it.

## Cancel the goal

Cancelling a goal (an `execute` key again) ends its plan at once. The answer is `202` with the goal, now showing
`cancelledAt`, the plan's new version with status `Cancelled` and no slots, and the commands the cancel created. The
plan's unsent starts and stops become `Cancelled`, with a reason naming the new version. When a start may already have
reached the wallbox, the cancel adds one `StopCharging`, due at once; otherwise `commands` is empty. The car and the
wallbox are free for a new goal straight away, and new prices or a drifting charge never re-plan a cancelled goal.

```sh
curl -s -X POST http://localhost:5080/v1/goals/<goal id>/cancel -H "X-Api-Key: $k" -H "Idempotency-Key: demo-cancel-1"
curl -s -H "X-Api-Key: $k" http://localhost:5080/v1/commands/<stop id>
curl -s -H "X-Api-Key: $k" http://localhost:5080/v1/goals/<goal id>/plan
```

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/v1/goals/<goal id>/cancel -Headers @{ 'X-Api-Key' = $k; 'Idempotency-Key' = 'demo-cancel-1' }
Invoke-RestMethod http://localhost:5080/v1/commands/<stop id> -Headers @{ 'X-Api-Key' = $k }
Invoke-RestMethod http://localhost:5080/v1/goals/<goal id>/plan -Headers @{ 'X-Api-Key' = $k }
```

The stop goes from `Pending` to `Confirmed` within seconds: the gateway sends `RemoteStopTransaction` to a wallbox
that is charging and confirms it when the wallbox reports the stop, and answers a wallbox that is idle with
`already-in-effect`, without a call. Its history shows each step. Repeating the cancel with the same `Idempotency-Key`
returns the same answer; a new key gets `409`, because the goal is already cancelled, and so does a `PATCH`.

## Observe a command

The stack's Aspire dashboard (<http://localhost:18888>) shows the traces, metrics and logs the roles export. The roles
in containers always export to it; the roles from source do when started with `OTEL_EXPORTER_OTLP_ENDPOINT`
([developer guide, step 5](development.md#run-the-roles-from-source)).

Post a direct `StartCharging` for the wallbox (above) and note the command id. In the dashboard:

- **Structured logs**: filter on `commandId` = the command id; every entry about the command carries it, with
  `deviceId` and `providerId`, and links to its trace.
- **Traces**: the command's trace holds spans from `cheaphours-api` (the `POST`), `cheaphours-worker` (the outbox
  publish, `dispatch StartCharging`, the result and `command confirm`) and `cheaphours-gateway` (the command's handling
  and the `ocpp RemoteStartTransaction` call). Each charger frame, poll and price import is a trace of its own.
- **Metrics**: `cheaphours.provider.requests` and `cheaphours.provider.request.duration` (vendor and OCPP calls),
  `cheaphours.provider.circuit.state`, `cheaphours.command.confirmation.duration`, `cheaphours.command.dead_lettered`,
  `cheaphours.outbox.lag`, `cheaphours.gateway.connections` and `cheaphours.telemetry.readings`, each tagged by
  provider, never by device.

## Open the dashboard

Open <http://localhost:5070>. The `web` service serves the page and forwards every `/v1` request to the API, so the
page and the API share one origin. Enter the demo key: it stays in that browser tab only and travels only in the
`X-Api-Key` header. The page shows the devices, today's and tomorrow's prices (Berlin days), the goals with a form to
set one, a goal's plan on the prices, and the savings of the last 30 days.

Everything but confirming a plan and cancelling a goal works with a `read` key. To see that, add a `read`-only key for the demo owner. The API
looks keys up in MongoDB by their SHA-256, so a key added there works at once:

```sh
r=$(openssl rand -hex 32); echo "read key: $r"
docker compose exec mongo mongosh cheaphours --quiet --eval "db.apiKeys.insertOne({ _id: '$(printf %s "$r" | sha256sum | cut -d' ' -f1)', name: 'demo-read', ownerId: 'own_demo', scopes: ['read'], createdAt: new Date(), updatedAt: new Date(), schemaVersion: 1 })"
```

```powershell
$r = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant(); "read key: $r"
$h = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($r))).ToLowerInvariant()
docker compose exec mongo mongosh cheaphours --quiet --eval "db.apiKeys.insertOne({ _id: '$h', name: 'demo-read', ownerId: 'own_demo', scopes: ['read'], createdAt: new Date(), updatedAt: new Date(), schemaVersion: 1 })"
```

With the `read` key, confirming a draft says an `execute` key is needed and the plan stays a draft, and so does
"Cancel goal". "Forget key" removes it; with the demo key, confirming lists the new commands and follows each one until
it is final. "Cancel goal" in the plan section does what [Cancel the goal](#cancel-the-goal) does: it asks first ("Keep
goal" sends nothing), then shows the `Cancelled` plan, says whether the wallbox is told to stop, and follows that stop
until it is final. With the API
stopped (`docker compose stop api`, or its terminal), each section says the API is unreachable.

## Re-link the car-cloud account

Revoking the account (`curl -s -X POST http://localhost:5090/admin/accounts/acct_demo/revoke`) makes the next poll
fail with `invalid_grant`: the worker logs that `carcloud` account `acct_demo` needs to be linked again and stops
polling it. The simulator also forgets rotated tokens when it restarts, which looks the same to the worker. To link
the account again, restart the simulator, which accepts its configured seed once more, then the worker, which gives
the marked account that seed again:

```sh
docker compose restart car-cloud
docker compose restart worker   # with the roles from source: stop the worker and start it again
```

The demo script does this by itself when it starts the system again over stored data.

## Stop

`scripts/demo.sh down` (or `scripts/demo.ps1 down`) stops everything and keeps the data; `reset` also deletes it and
keeps `.env`. With the roles from source, stop them in their terminals and run `docker compose down` (`-v` deletes the
data).
