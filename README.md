# Securo Launcher

Securo Launcher runs Securo’s production Docker stack on Windows x64 and opens it in your default browser. A Securo checkout or manually prepared installation is optional.

## Run

1. Install a current [Docker Desktop for Windows](https://docs.docker.com/desktop/setup/install/windows-install/) with Linux containers and Docker Compose 2.24.4 or later. Complete Docker Desktop’s first-run setup.
2. Double-click `SecuroLauncher.exe`. On first run, the launcher fetches the [pinned upstream production Compose file](https://github.com/securo-finance/securo/blob/98332fb83ba1b7f1cc660542b60c2a01c7012caf/docker-compose.prod.yml) from GitHub, verifies it, and caches it under `%LOCALAPPDATA%\SecuroLauncher\deployment`. Docker downloads the pinned Securo images from GitHub Container Registry and the database and cache images from Docker Hub.
3. Securo opens at `http://localhost:3000` after the frontend and API respond. Use **Stop Securo** for a verified graceful shutdown.

Subsequent launches use the cached Compose file and fetch the same pinned images only if missing. Docker stores financial data in the deployment’s named volumes. Keep the generated `.env` with the deployment when backing it up.

## Existing Securo projects

To use an existing project, open **Settings** and choose the folder containing its production Compose file. Leave the project name and URL blank for discovery, or enter the same custom project name already in Docker Desktop. This mode uses images already present in Docker.

Securo’s production Compose file publishes the frontend on all interfaces by default. The launcher applies loopback bindings when it creates containers. Existing containers retain their bindings, so an existing installation with a wide binding needs the [one-time localhost setup](docs/troubleshooting.md#existing-container-has-a-wide-port-binding).

For a managed deployment, set the application URL in Settings before the frontend container is created to choose a custom port. For an existing project, set `FRONTEND_PORT` and the corresponding `FRONTEND_URL` in Securo’s `.env`. An explicit application URL must match the published port and use `localhost` or `127.0.0.1`.

Launcher preferences live at `%LOCALAPPDATA%\SecuroLauncher\settings.json`. Securo continues to manage its own authentication, environment, database, and volumes. The normal upstream startup can run its bundled `migrate` service. The launcher uses cached images and preserves existing containers.

Docker Desktop shutdown is opt-in. It applies to Desktop started by the current launcher session and requires an idle engine, inactive Swarm, disabled Kubernetes, and verified WSL state. The launcher uses Docker Desktop’s normal stop command. Concurrent activity from other tools can change the host state after the final check. Keep this option off on a shared Docker host.

## Build and release

Install the .NET 10 SDK on Windows x64 and run from the repository root.

```powershell
.\scripts\build.ps1
.\scripts\publish.ps1
```

The build script compiles the solution and runs the mocked lifecycle tests. The publish script first runs those checks, then writes the self-contained `artifacts\win-x64\SecuroLauncher.exe` and its SHA-256 checksum. Package restore requires access to NuGet or an equivalent package cache. The published executable includes .NET and WPF.

See [troubleshooting and the Windows validation checklist](docs/troubleshooting.md).
