# HomeOps

HomeOps collects home measurements, stores their history in SQL Server and exposes HTTP endpoints. The simulator, local SmartThings event stream and SMHI weather polling can run together.

HomeOps hosts the optional [Operations Center 1.0 Overview](http://localhost:54110/operations/overview) on the BQ host. The [Operations Center guide](docs/OPERATIONS_CENTER.md) covers the recommended display, alternative routes, data sources, configuration and operation.

## Configuration

The required SQL Server connection string uses standard .NET configuration. Set it locally with the `ConnectionStrings__HomeOps` environment variable (two underscores):

```powershell
$env:ConnectionStrings__HomeOps = "Server=localhost;Database=HomeOps;User Id=sa;Password=<password>;TrustServerCertificate=True"
```

The SQL login must be able to create or update the configured database. The service applies its checked-in Entity Framework Core migrations during startup. It stops with an error if the connection string is missing or SQL Server cannot be reached.

All enabled sources run immediately after startup. Sources without their own interval use `Acquisition__IntervalSeconds` (default 30 seconds; values below one second are treated as one second). Source polling is concurrent, with `Acquisition__MaxConcurrentSourceReads` controlling the limit (default 4, clamped to 1-16). The simulator is enabled by default and records temperature, humidity, and a 0/1 occupied state for one living-room device. Disable it with `Simulator__Enabled=false`.

### SmartThings

HomeOps receives Edge driver events from the existing hub over certificate-pinned HTTPS SSE. The only SmartThings cloud dependency in normal operation is OAuth renewal. The local collector uses existing SQL device and point mappings. It never enumerates cloud devices or automatically creates points. See [local discovery](docs/smartthings-local-discovery.md) for wire examples and limitations.

Register an API Access App with the read-only `r:devices:*` scope and an HTTPS redirect URI ending in `/smartthings/oauth/callback`. Configure its credentials outside source control and mount a separate durable directory for ASP.NET Core data-protection keys:

```powershell
$env:SmartThings__Enabled = "true"
$env:SmartThings__AuthenticationMode = "OAuth"
$env:SmartThings__HubAddress = "<private IPv4>"
$env:SmartThings__HubCertificateSha256 = "<64 hexadecimal digits from the verified hub certificate>"
$env:SmartThings__ClientId = "<client-id>"
$env:SmartThings__ClientSecret = "<client-secret>"
$env:SmartThings__RedirectUri = "https://homeops.example/smartthings/oauth/callback"
$env:SmartThings__DataProtectionKeysPath = "C:\homeops-secrets\data-protection"
```

Start HomeOps, then visit `/admin/smartthings/authorize` from the private owner/admin network. That endpoint redirects to SmartThings consent; only the callback needs to be publicly reachable. If a reverse proxy exposes HomeOps, it must deny public access to `/admin/smartthings/authorize` while allowing `/smartthings/oauth/callback`. HomeOps stores a hashed, ten-minute, single-use OAuth state and accepts a callback only once. After consent, encrypted access and refresh tokens are stored in SQL Server. The data-protection key directory must be persistent, backed up separately from the database, writable by the application user, and unavailable to untrusted users. Losing either the database or matching key ring requires reauthorization.

An already authorized installation reuses the encrypted token pair. HomeOps reopens the stream five minutes before expiry and renews using the existing OAuth provider. HTTP 401 or 403 triggers one refresh and retry. A revoked grant or lost key ring requires owner authorization. Transient errors use bounded exponential retry with jitter (1–120 seconds). The collector ends a stalled read after ten minutes. PAT mode and CLI credential files are not used.

The endpoint is `https://<hub>:9495/drivers/logs`. Verify the LAN address and SHA-256 leaf certificate digest independently when commissioning or rotating a certificate. On pin mismatch, expiry or an invalid private address the connection fails closed. Keep these settings in user secrets or deployment configuration. A stream interruption can lose events. There is no startup snapshot or replay. Stored values remain available, and Operations marks individual points unconfirmed until observed again.

`GET /api/operations` exposes `sources.acquisition.data.stream` with session times, OAuth expiry, activity, errors, reconnect attempts, unsupported capabilities and unobserved point IDs. Stream counters and current-session confirmations reset on restart. Each accepted local report saves its receipt and provider timestamps on the point, including unchanged values. Device activity uses the newest point receipt, or the persisted monitoring start for a device that has never reported. Historical changes alone cannot establish communication. Under `Operations:Acquisition`, `StreamDisconnectMinutes`, `StreamAuthenticationFailureMinutes` and `StreamFaultMinutes` default to 5, and `StreamSilenceMinutes` defaults to 60. `SmartThings:DeviceQuietHours` defaults to 24 for temperature-reporting devices.

Quiet-device cards use the configured device name and Stockholm time. They show the last local receipt or, when unavailable, the last recorded raw change. Battery percentages use the timestamp of the recorded battery value. Ages refresh with the condition. An open condition survives a restart without receipt history and resolves on renewed reporting. The device ID remains part of the stable condition key. `Operations:Mobile:Push:SmartThingsHealth` controls push delivery.

SmartThings motion and temperature are stabilized before publication in `GET /api/measurements/latest`. Active motion appears immediately. Each active observation restarts `SmartThings:MotionHoldSeconds` (configured 180 seconds), then the existing hold timer publishes inactive. `SmartThings:TemperatureDeadbandCelsius` (configured 0.5 °C) suppresses smaller changes relative to the last exposed value, with equivalent conversion for Fahrenheit. Both settings must be positive.

The local collector recognizes the following capability attributes when emitted by a driver and mapped in SQL. A switch on/off event cannot supply a power reading.

- `temperatureMeasurement/temperature`
- `relativeHumidityMeasurement/humidity`
- `battery/battery`
- `powerMeter/power`
- `energyMeter/energy`
- `motionSensor/motion` (`active` = 1, `inactive` = 0)
- `contactSensor/contact` (`open` = 1, `closed` = 0)

Point keys have the form `component/capability/attribute`, so the same capability on different device components remains distinct. Attribute timestamps and units are preserved when present; collection time is used when the timestamp is absent or invalid. Motion and contact are exposed as boolean points without units. Other non-numeric values, unknown sensor states, and unlisted capabilities are ignored.

SmartThings contacts preserve `lastOpened` and `lastClosed`. Only an observed transition between consecutive valid states in one uninterrupted session can advance a timestamp. The first state after a gap establishes a baseline. No historical transitions are inferred or fetched from the cloud.

The collector preserves `smartthings` source IDs, full device UUIDs and component keys. New devices require deliberate mapping. Changes to Edge driver log formatting may require parser updates.

By default, HomeOps stores a new raw history row only when a point's numeric value differs from its latest stored value. This avoids repeated unchanged simulator and SmartThings observations. SmartThings stabilization does not discard those changed raw rows: point history retains provider values and timestamps for diagnostics, while `/api/measurements/latest` reads the separately persisted exposed state. Sources whose observations have provider timestamps can opt into the timestamp-based history semantics described below for SMHI.

### SMHI weather observations

The SMHI source is disabled by default and retrieves actual observations for one explicitly configured Swedish meteorological station. Choose a station that exposes the measurements you need, then enable it with its numeric SMHI station identifier:

```powershell
$env:SmhiWeather__Enabled = "true"
$env:SmhiWeather__StationId = "<station-id>"
$env:SmhiWeather__StationName = "<display-name>" # optional
```

No API key is required. HomeOps requests the latest-hour observation for outdoor temperature (SMHI parameter 1), relative humidity (6), sea-level air pressure (9), wind speed (4), and optional hourly precipitation (7). A measurement that the selected station does not expose, or whose response has no numeric observation, is omitted. Values use canonical units `°C`, `%`, `hPa`, `m/s`, and `mm`, and retain the provider's observation timestamp.

SMHI weather polling defaults to every 15 minutes, independently of the simulator and other sources. Override it with `SmhiWeather__PollingIntervalMinutes`; the HTTP timeout is controlled by `SmhiWeather__TimeoutSeconds` (default 15). `SmhiWeather__BaseUrl` is also configurable for testing or compatible mirrors. Interval and timeout values must be greater than zero.

The persisted source is `smhi`, and the configured station ID is its stable device identity; changing the optional display name does not create a new device. Weather history stores each distinct provider timestamp even when its value is unchanged, while repeated polls of the same timestamp are ignored.

SMHI open data is provided under Creative Commons Attribution 4.0 terms. Review the current [SMHI open-data conditions](https://www.smhi.se/data/om-smhis-data/villkor-for-anvandning) when redistributing the data.

### SMHI forecast

The optional forecast resource is separate from station observations and does not write to SQL Server. Configure a point within SMHI's SNOW forecast area, using WGS84 latitude and longitude:

```powershell
$env:SmhiForecast__Enabled = "true"
$env:SmhiForecast__Latitude = "59.33"
$env:SmhiForecast__Longitude = "18.07"
```

`GET /api/forecast` returns every period provided by [SMHI's SNOW1gv1 point forecast](https://www.smhi.se/data/sok-oppna-data-i-utforskaren/meteorologisk-prognos-api). It reports the requested coordinates, the nearest forecast grid point used by SMHI, `createdTime` and `referenceTime` when provided, and the local `retrievedAt` time. Each period has `validTime`, `intervalParametersStartTime` when provided, selected planning fields, and `rawValues` containing every provider parameter under its original name. The precipitation amount covers the interval from `intervalParametersStartTime` to `validTime`. Missing selected fields and SMHI's `9999` missing-value sentinel appear as `null` in the planning fields; raw values remain unchanged. Units are °C for `temperatureCelsius`, mm for deterministic mean `precipitationAmountMillimeters`, m/s for `windSpeedMetersPerSecond`, and km for `visibilityKilometers`. `precipitationType` and `weatherSymbol` are SMHI codes; consult the [parameter reference](https://opendata.smhi.se/metfcst/snow1gv1/parameters) for their interpretation. Forecast periods are not necessarily one hour apart, so use their supplied validity times rather than assuming a fixed interval.

The endpoint is absent when disabled. When enabled, it fetches on demand and reuses a successful response for 15 minutes (`SmhiForecast__CacheMinutes`). After a failed refresh it serves the last response with `stale: true`, retains its original `retrievedAt` time, and waits one minute before retrying. If no successful response exists, it returns HTTP 503. `SmhiForecast__BaseUrl` defaults to the public SNOW1gv1 API; `SmhiForecast__TimeoutSeconds` defaults to 15. Coordinates, URL, timeout, and cache duration are validated at startup when enabled. No key is required; attribute redistributed data to SMHI under the [SMHI open-data conditions](https://www.smhi.se/data/om-smhis-data/villkor-for-anvandning).

## Run locally

.NET 10 SDK and an existing SQL Server are required.

```powershell
dotnet restore
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/HomeOps.Api
```

The address is printed by ASP.NET Core at startup. To select one explicitly, set `ASPNETCORE_URLS`, for example `http://localhost:8080`.

Open `/dashboard/` on that address (for example, `http://localhost:8080/dashboard/`) to view the latest measurements grouped by device. The dashboard refreshes every 30 seconds and displays timestamps in the browser's local timezone. It shows only measurement points that have at least one recorded value. Devices can be disabled and re-enabled from the dashboard; disabled devices remain visible there but are hidden from the public device and measurement endpoints.
When running in the `Development` environment, interactive Swagger UI is available at `/swagger` and the OpenAPI document at `/swagger/v1/swagger.json`. These endpoints are not exposed in other environments.

## Run as a container

Build the Linux image from the repository root:

```console
docker build -t homeops .
```

Run it with a connection string that is reachable from inside the container. On Docker Desktop, `host.docker.internal` commonly addresses SQL Server on the host:

```console
docker run --rm -p 8080:8080 -e "ConnectionStrings__HomeOps=Server=host.docker.internal;Database=HomeOps;User Id=sa;Password=<password>;TrustServerCertificate=True" homeops
```

For a remote SQL Server, replace the server and credentials as appropriate. Keep real credentials in environment or secret configuration, not in source control.

## HTTP API

- `GET /api/devices` lists known devices and their measurement points.
- `GET /api/context/history` returns loopback-only device activity, selected digital counts and observed environmental summaries. See [contract, coverage and examples](docs/activity-history.md).
- `GET /api/measurements/latest` returns the latest stored value for every known point that has recorded data.
- `GET /api/forecast` returns the configured SMHI point forecast when enabled.
- `GET /api/measurement-points/{pointId}/history` returns newest-first history for one point.
- `POST /api/displays/{id}/messages` queues `{ "text": "..." }` for a display.
- `GET /api/displays/{id}/messages/next` returns and removes the oldest queued message, or returns `204 No Content` when none is queued.

Disabled devices are omitted from the device and latest-measurement lists, and their measurement-point history returns `404 Not Found`. Existing endpoint URLs and response shapes are unchanged.

History accepts optional ISO 8601 `from` and `to` timestamps and a `limit`. The default limit is 500 and the maximum is 5,000. For example:

```text
GET /api/measurement-points/1/history?from=2026-09-11T00:00:00Z&limit=100
```

All values are numeric decimals. The `kind` and `unit` fields describe interpretation; the simulated boolean point uses `kind: "boolean"`, no unit, and values `0` or `1`.

Display queues are in memory and are cleared when HomeOps restarts. Each case-sensitive display ID has an independent FIFO queue limited to 20 messages. Text is limited to 1,024 UTF-8 bytes. A full queue rejects a new message with `429 Too Many Requests`; consuming a message provides at-most-once delivery.
