# Build and run DumpToolbox

## Requirements

- .NET 8 SDK
- Windows, Linux or another platform supported by Avalonia and the project's runtime dependencies

The repository pins its expected SDK through `global.json` and enables deterministic builds through `Directory.Build.props`.

## Build and test

```powershell
dotnet restore DumpToolbox.sln
dotnet build DumpToolbox.sln --configuration Release --no-restore
dotnet test DumpToolbox.sln --configuration Release --no-build
```

Run the desktop application during development with:

```powershell
dotnet run --project DumpToolbox/DumpToolbox.csproj
```

## Publish

Publish a Windows x64 executable for systems with the .NET 8 runtime installed.

```powershell
dotnet publish DumpToolbox/DumpToolbox.csproj `
  --configuration Release `
  --runtime win-x64 `
  --self-contained false `
  -p:PublishSingleFile=true
```

Use the matching runtime identifier for other platforms. External `ffmpeg`/`ffprobe` binaries are needed only for the audio formats described in the Audio guide.
