# Building and testing

Requirements are Windows x64, .NET 10 SDK, PowerShell, and Windows' built-in SQLite library. The runtime package is self-contained.

\`\`\`powershell
dotnet build OpenAIWorkTank.csproj -c Release
dotnet run --project Tests/OpenAIWorkTank.Tests.csproj -c Release
.\build.ps1 -Installer
\`\`\`

To use a custom SDK installation, pass its full path using the build script's DotnetPath parameter.

The Git repository contains source and the application icon. Build output, telemetry databases, user settings, and release ZIPs are excluded. Setup and portable output names contain the version. The tests exercise synthetic account and local-file sharing data without requiring a cloud account.
