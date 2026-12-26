# Contributing

How to build HSM from the source, run its tests and find your way in the repository.

## Parts

| Part | Where | Technology |
|---|---|---|
| Server and web UI | `src/server` | ASP.NET Core 8, TypeScript |
| Storage | `src/database` | LevelDB |
| .NET collector | `src/collector` | .NET 8 and .NET Framework 4.7.2 |
| C++ collector | `src/native/collector` | C++17, CMake |
| HSM Agent for Windows | `src/agent` | C++17 on the C++ collector |
| Linux probe | `src/probe-linux` | Rust |
| Shared data contracts | `src/api` | .NET |

## Build and run

You need the .NET 8 SDK and Node.js 20. The build of the server also builds the web UI.

```bash
git clone https://github.com/SoftFx/Hierarchical-Sensor-Monitoring
cd Hierarchical-Sensor-Monitoring
dotnet build src/server/HSMServer/HSMServer.sln
dotnet build src/collector/HSMDataCollector.sln
cmake -S src/native/collector -B build/native-collector
cmake --build build/native-collector --config Release --parallel
```

A server in Docker from your working copy, on Windows: `scripts/local-docker-build.ps1`.

## Test

```bash
dotnet test src/collector/HSMDataCollector.Tests/
dotnet test src/tests/HSMServer.Core.Tests/
dotnet test src/tests/HSMDatabase.LevelDB.Tests/
ctest --test-dir build/native-collector -C Release --output-on-failure
```

Tests of the web UI are in `src/tests/Autotests` (Playwright) and need a running server.

Both collectors must behave the same. A change of what a collector does comes with a scenario in
`tests/conformance` that runs against both.

## Read before you change something

- [`CLAUDE.md`](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/CLAUDE.md): the
  rules of the project, for people and AI agents alike.
- [`aicontext/`](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/aicontext/README.md):
  how each feature works, and what must stay true. Change it together with the code.
- [`docs/decisions/`](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/tree/master/docs/decisions):
  why things are as they are.

## Send a change

1. Open an [issue](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues), or comment on an
   existing one, before a larger change.
2. Branch from `master`. Comments in code are in English.
3. Run the tests of what you touched.
4. Open a pull request and say what changes for the user. The public interfaces of the collectors and
   the formats on disk must stay compatible.

## Change this wiki

The pages are in `docs/wiki` of the repository and are published from there. Send changes as a pull
request: an edit made on GitHub's wiki page does not reach the repository and is replaced in the end.

- A page whose last line says that it is generated is written by `scripts/wiki-reference.py`. Change the
  script or the source, not the page.
- When you change what a page describes, change the page too. `scripts/wiki-freshness.py` lists the
  pages that a set of commits may have made wrong.

## See also

- [Version Compatibility](Reference-Version-Compatibility)
