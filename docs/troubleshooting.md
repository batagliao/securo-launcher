# Troubleshooting

Open **Diagnostic log** for launcher events. For individual container errors, open the matching project in Docker Desktop and inspect its logs locally. Docker and Securo diagnostics can contain credentials.

| Symptom | What to check |
| --- | --- |
| Docker Desktop or Compose is missing | Install or update Docker Desktop, complete first-run prompts, and select Linux containers. |
| Engine unavailable or startup timeout | Start Docker Desktop and check `docker --context desktop-linux info`. Confirm the expected Docker Desktop context exists and uses the local Linux engine. |
| Managed first run cannot download Securo | Check that GitHub, GitHub Container Registry, and Docker Hub are reachable. Click **Start Securo** again to retry. |
| Compose configuration rejected | In the selected folder, run `docker compose -f docker-compose.prod.yml config --quiet`. Check `.env`, the filename, and the project name. Disable optional reverse-proxy routing for local use. |
| Compose cannot bring up the stack | Check for occupied ports, missing images, and failed health checks in Docker Desktop. Pull missing images explicitly using the upstream instructions. |
| Failed migration or API never becomes ready | Inspect the `migrate`, `backend`, and `db` services in Docker Desktop. Successful one-shot migration is shown as **Completed**. |
| URL and port disagree | Set the port and origin in Securo’s `.env` and leave the launcher URL blank to detect the port. Existing port mappings require a deliberate container recreation before a port change takes effect. |
| Startup canceled or timed out | Check the service list for a partial startup, then click **Stop Securo** or retry after resolving the cause. |
| Stop cannot verify shutdown | Check that the Docker engine is reachable and inspect the matching stack for paused services or orphaned containers from an older Compose configuration. |
| Docker Desktop stays open | The launcher leaves it open when ownership or idleness cannot be established. Check unrelated containers, WSL distributions, Kubernetes, and Swarm. |

## Securo update did not finish

If the launcher shows a database backup path after an unsuccessful update, select **Restore to a new volume**. The file picker suggests the update backup. For updates performed by a launcher with recovery support, the restore uses the release that was installed before the update.

The archive in `deployment\upgrade-backups` contains the Securo database as it existed before the update. After the restore passes verification, **Use restored database** selects it for the next startup and records the previous volume in `deployment\release.json`. Attachments and other files remain in their existing Docker volumes. An archive from a different installation may need a separate copy of its attachments and compatible encryption settings.

If preparation fails before any upgrade starts, correct the reported issue, then start the installed release or check for updates again.

## Existing container has a wide port binding

Port bindings are set when Docker creates the container. To adopt an existing stack, keep the same Compose project, images, volumes, and frontend origin. Use a local Compose override to replace the wide mapping, then recreate the affected service. This is a one-time manual operation.

For the upstream default frontend port, save this example as `compose.local.yml` beside the production Compose file. Substitute the current frontend port if customized.

```yaml
services:
  frontend:
    ports: !override
      - "127.0.0.1:3000:8080"
```

From the Securo installation directory, check the override and stop the project with the launcher. Start Docker Desktop again if it was stopped. Use the actual project name in place of `securo` if customized.

```powershell
docker --context desktop-linux compose -p securo -f docker-compose.prod.yml -f compose.local.yml config --quiet
docker --context desktop-linux compose -p securo -f docker-compose.prod.yml -f compose.local.yml up --no-start --no-deps --force-recreate --no-build --pull never frontend
```

The second command replaces the frontend container. It leaves the database and its volumes in place. Check existing backup and storage settings before applying a similar change to a customized data-bearing service. If the backend or an optional service publishes a wide port, apply a matching loopback override to that service too. Keep selecting the original production Compose filename in the launcher, which generates its own loopback override for startup.

## Windows validation checklist

Run on a compatible Windows machine with Docker Desktop and a disposable Securo installation. Use test data.

1. Start with Docker Desktop closed. Double-click the published executable with no configured folder. Verify the launcher fetches the production Compose file, pulls missing images, and opens the dedicated window once the frontend and API respond. Click **Open Securo** again and confirm it activates the same window. On a test machine without the WebView2 Runtime, verify that Securo opens in the default browser.
2. Confirm a second launcher instance exits and that Docker reports the published ports bound to loopback. Verify access from another machine on the LAN fails.
3. Check that CPU and RAM readings appear for running services and that the completed migration shows dashes. Create a test record, stop Securo, start again, and verify the record and the original database container and volume are present.
4. Start an unrelated test container and a non-Docker WSL distribution. Verify the launcher stops only the configured Compose project and leaves Docker Desktop and WSL running. Repeat with an idle host and Desktop started by the launcher to exercise the opt-in Desktop shutdown.
5. Try a missing prerequisite, occupied frontend port, unhealthy service, and a startup interrupted with **Cancel startup**. Confirm the launcher shows an actionable message and can recover after the cause is fixed.
6. Close the launcher with a running stack, choose to stop, and verify the project is stopped and the launcher process exits.
