# Aurex Sync Agent

The agent keeps a full local snapshot of turnstile-enabled members, makes access
decisions while the internet is unavailable, opens the gate over the LAN, and
uploads attendance through a durable SQLite outbox.

Production data is stored in `C:\ProgramData\Aurex\agent.db`. The database
contains the member cache, retained attendance queue, controller-card command
queue, controller heartbeat state, non-secret runtime settings, and a bounded
sync log. Cloud and controller tokens remain in production configuration or
environment variables rather than plaintext database rows.

Cloud users can queue a remote open with `POST /api/turnstile/commands`. The
agent polls for commands, opens the configured controller, stores the result
locally, and acknowledges success or failure to Laravel.

Cloud failures are isolated from LAN controller polling. Existing local member
data continues to authorize scans, and attendance remains in SQLite until a
later cloud sync succeeds.

Each cloud member snapshot is compared with the cards successfully applied to
the controller. Active numeric cards produce `ADD_CARD` or `UPDATE_CARD`
commands; expired, suspended, and removed cards produce `DELETE_CARD` commands.
Commands remain pending and retry with backoff while the controller is offline.

## Configure

1. Run the Laravel migration.
2. Assign each member a unique `access_code`.
3. Create a dedicated active Aurex user, log in through `POST /api/login`, and put
   its bearer token in `appsettings.Production.json`.
4. Set the cloud URL, controller IP, API key, zero-based door number, and serial.
5. Configure the controller callback host as described below, then enable it.

Secrets can be supplied without writing them to disk:

```powershell
$env:Agent__Cloud__Token = "token"
$env:Agent__Controller__ApiKey = "<controller-api-key>"
dotnet run --project .\service
```

For direct DLL execution, use the publish folder as the working directory so
`appsettings.json` is loaded.

Test a scan locally:

```powershell
Invoke-RestMethod http://127.0.0.1:5077/api/access/scan `
  -Method Post -ContentType application/json `
  -Body '{"credential":"CARD-001","event_id":"test-001"}'
```

Queue a remote open through Laravel:

```powershell
Invoke-RestMethod https://your-aurex-domain.example/api/turnstile/commands `
  -Method Post `
  -Headers @{ Authorization = "Bearer $token"; Accept = "application/json" } `
  -ContentType application/json `
  -Body '{"agent_id":"gym-main-entrance","reason":"Front desk remote open"}'
```

## Controller contract

The adapter implements `WebApi HTTP Protocol V1.0`:

- Commands use `POST http://CONTROLLER_IP/HttpApi?ApiKey=...`.
- Remote opening sends `method: OpenDoor` with zero-based `Door` and `Open: 1`.
- The controller pushes `Status`, `CardEvent`, and `AlarmEvent` to
  `POST /api/controller/callback`.
- Card and alarm responses echo the controller's record `Index`, allowing the
  controller to remove the acknowledged record.

In the controller web interface, configure HTTP protocol `1`, the Windows
computer's LAN IP without `http://`, port `5077`, and the callback path as:

```text
/api/controller/callback
```

The agent also accepts `/api/AcsEvent` and `/api/AcsStatus` for older firmware
that uses those route aliases.

Allow inbound TCP port `5077` only from the controller's IP in Windows Firewall.
The configured `Serial` is checked on every callback when it is non-empty.

## Windows service

Create the standalone Windows executable:

```powershell
.\service\publish-windows.ps1
```

The executable and configuration files are written to
`service\publish\win-x64`. It is self-contained and does not require a separate
.NET installation.

Copy `appsettings.Production.example.json` to `appsettings.Production.json`,
configure it, then run the installation helper from an elevated PowerShell
prompt:

```powershell
.\service\install-service.ps1
```

The installer configures automatic startup and restart-on-failure. The service
listens on port `5077` so the controller can push events. Use `GET /health` for
basic process monitoring and `GET /api/status` for member, queue, and controller
heartbeat status.
