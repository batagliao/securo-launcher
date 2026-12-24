# Securo Launcher

Securo Launcher runs Securo’s production Docker stack on Windows x64 and opens it in a dedicated window. A Securo checkout or manually prepared installation is optional.

## Run

1. Install a current [Docker Desktop for Windows](https://docs.docker.com/desktop/setup/install/windows-install/) with Linux containers and Docker Compose 2.24.4 or later. Complete Docker Desktop’s first-run setup.
2. Double-click `SecuroLauncher.exe`. On first run, the launcher fetches the production Compose file from [Securo's latest stable release](https://github.com/securo-finance/securo/releases/latest) and caches it under `%LOCALAPPDATA%\SecuroLauncher\deployment`. Docker downloads digest-pinned Securo images from GitHub Container Registry and the database and cache images from Docker Hub.
3. Securo opens at `http://localhost:3000` in a dedicated WebView2 window after the frontend and API respond. If the WebView2 window cannot start, the launcher opens your default browser. Use **Stop Securo** for a verified graceful shutdown.

The service list shows the latest CPU percentage and RAM usage against the Docker-reported limit. Services with multiple running containers show one value per container. A dash means a reading is unavailable.

Subsequent launches use the installed release's cached configuration and fetch the same pinned images only if missing. Docker stores financial data in the deployment’s named volumes. Keep the generated `.env` with the deployment when backing it up.

## Update a managed deployment

The launcher checks for a newer stable Securo release on launch. You can also select **Check for updates**. **Later** keeps the installed release active, including when GitHub is unreachable.

**Update** downloads and checks the candidate first, pauses Securo, verifies a PostgreSQL backup, then recreates changed containers and waits for Securo’s migration and health checks. The launcher keeps the existing database and cache image digests and persistent volumes. Changes to the database service or existing volume layout require a separate upgrade procedure.

If the candidate cannot start after the backup is verified, the launcher stops the deployment, reports the backup path, and blocks regular startup so an older app cannot use a potentially migrated database. The previous Compose and image lock remain available for recovery. See [troubleshooting](docs/troubleshooting.md#securo-update-did-not-finish).

## Restore a database backup

In the managed deployment, choose **Restore to a new volume** and select a trusted PostgreSQL custom-format dump. The launcher restores into fresh Docker storage and verifies Securo’s schema, frontend, and API in an isolated network. A failed or canceled attempt leaves any created volume available for inspection. Retrying creates a fresh volume.

Review the result before choosing **Use restored database**. This stops the managed project, selects the verified volume and compatible release, and leaves Securo stopped. Click **Start Securo** to open the restored database. The old database volume is retained. A database dump covers database records. Attachment files, external storage, and the encryption key from another installation are outside the dump.

## Existing Securo projects

To use an existing project, open **Settings** and choose the folder containing its production Compose file. Leave the project name and URL blank for discovery, or enter the same custom project name already in Docker Desktop. This mode uses images already present in Docker.

Securo’s production Compose file publishes the frontend on all interfaces by default. The launcher applies loopback bindings when it creates containers. Existing containers retain their bindings, so an existing installation with a wide binding needs the [one-time localhost setup](docs/troubleshooting.md#existing-container-has-a-wide-port-binding).

For a managed deployment, set the application URL in Settings before the frontend container is created to choose a custom port. For an existing project, set `FRONTEND_PORT` and the corresponding `FRONTEND_URL` in Securo’s `.env`. An explicit application URL must match the published port and use `localhost` or `127.0.0.1`.

Launcher preferences live at `%LOCALAPPDATA%\SecuroLauncher\settings.json`. Securo continues to manage its own authentication, environment, database, and volumes. The normal upstream startup can run its bundled `migrate` service. Regular startup preserves existing containers.

Docker Desktop shutdown is opt-in. It applies to Desktop started by the current launcher session and requires an idle engine, inactive Swarm, disabled Kubernetes, and verified WSL state. The launcher uses Docker Desktop’s normal stop command. Concurrent activity from other tools can change the host state after the final check. Keep this option off on a shared Docker host.

## Build and release

Install the .NET 10 SDK on Windows x64 and run from the repository root.

```powershell
.\scripts\build.ps1
.\scripts\publish.ps1
```

The build script compiles the solution and runs the mocked lifecycle tests. The publish script first runs those checks, then writes the self-contained `artifacts\win-x64\SecuroLauncher.exe` and its SHA-256 checksum. Package restore requires access to NuGet or an equivalent package cache. The published executable includes .NET and WPF.

GitHub Actions runs the Windows build and tests for pull requests targeting `main` and for pushes to `main`. A pushed launcher version tag builds, tests, and packages the tagged commit. After those steps pass, the workflow publishes the executable and checksum as GitHub release assets. A tag with a prerelease suffix creates a GitHub prerelease.

Create a tag from the intended launcher commit on `main` when ready to publish. For example, from an up-to-date `main` checkout:

```powershell
git tag -a v0.1.0-preview.1 -m "Securo Launcher v0.1.0-preview.1"
git push origin v0.1.0-preview.1
```

See [troubleshooting and the Windows validation checklist](docs/troubleshooting.md).
