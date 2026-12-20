# Codex Observatory

An independent Windows desktop quota monitor for Codex. The dashboard uses the installed, authenticated Codex CLI App Server and local session telemetry to display account quotas, quota reset times, gift expiry information, history, models, projects and conversations.

## Screenshots

The screenshots show an example session with account and project information.

![Quota overview](docs/screenshots/quota-overview.png)

![Model distribution](docs/screenshots/models.png)

![Projects](docs/screenshots/projects.png)

## Getting started

- Windows 10/11 x64 and an installed Codex CLI signed in to your own account are required.
- Choose the Windows ZIP for your preferred build on the [Releases page](../../releases), extract it to a writable folder, and start the included program. The portable build needs no installation. The setup ZIP contains the optional installer.
- The application opens from the notification area. The icon shows weekly remaining quota. The context menu opens the dashboard, both reset times, the optional bridge and Windows startup settings.
- The current interface is Hungarian. Displayed times follow the Windows local time zone. Unknown or unsupported data appears as unavailable.

## OpenAI Dots Bridge (optional)

The bridge is disabled by default. It writes JSON telemetry to an existing folder selected by the user. Google Drive for desktop, Dropbox, OneDrive or another synchronization tool can synchronize the selected folder, or it can be a shared network folder. Authentication and cloud transfers are managed by the user's own synchronization client.

1. In the tray menu, open **OpenAI Dots Híd**. It opens Settings.
2. Choose an existing synchronized folder, enable the bridge, and save. By default, sharing includes quota history and gift observations for the reported account, plus a generated device alias and account-derived grouping ID.
3. To share model, project and local usage records too, explicitly enable the detailed sharing option. Project names and thread identifiers may be included. Conversation titles and prompts stay local.
4. Install the app on another Windows device and choose the same synchronized folder while signed in to the same Codex account. Each device has its own generated ID and documents.

The app verifies local file readback. Cloud upload and delivery depend on the external synchronization client. Use a folder you control. Disabling sharing stops future exports. Existing files remain available to their original recipients until you remove them.

## Build from source

Install .NET 10 SDK on Windows and run:

```powershell
.\build.ps1 -Installer
```

The build runs the test suite and creates Windows x64 self-contained EXE files under the ignored Final directory. See [BUILD.md](BUILD.md) for details.

## Data and privacy

Application data lives under the current user's local application-data directory, in CodexObservatoryPublic. The public edition creates its own settings and SQLite database. It reads existing Codex CLI data without requesting a new login or collecting an OAuth token. Local model statistics count observed tokens. Subscription quota percentages reflect the service-reported account quota. Unsupported native usage fields remain unavailable.

This is an independent community project and is not affiliated with or endorsed by OpenAI.

## License

GNU General Public License version 3. See [LICENSE](LICENSE). Contributions and personal customization are welcome.
