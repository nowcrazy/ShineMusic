# Isolated backend verification

Updated: 2026-12-08 (CI documentation review; not a new full regression result).

## Unified CI preflight versus this low-level script

Routine commits do not require a full local CI run or manual checks of every feature.
GitHub automatically runs `quick` for PRs targeting `main`, and `full` after pushes to
`main`. When local pre-push verification is useful, choose one command below from the
repository root using PowerShell 7. The script runs the automated checks for you:

```powershell
# Full functional verification before a main push (includes browser checks)
pwsh -NoProfile -File ./scripts/Invoke-CI.ps1 -Profile full

# Changed-module verification before a PR
pwsh -NoProfile -File ./scripts/Invoke-CI.ps1 -Profile quick -BaseRef origin/main
```

Choose the command for your workflow; running both before every commit is unnecessary.
Manual account, visual or physical-device acceptance is scoped to relevant changes.
Local and GitHub execution share the plan and command definitions. For everyday use,
start with the [root README commands](../README.md#提交前-ci-预检); the low-level backend
commands later in this document are for reproducing backend failures.

Update the local target-branch reference before planning. The default `quick` selects affected
modules and backend test groups from committed differences and local staged, unstaged and untracked changes.
`preflight` retains the broader affected-module selection and runs all non-scale backend tests when the backend is selected;
unknown paths or an unresolved base select all functional and scale checks conservatively. Regenerate the plan after
source, lockfile, configuration or documentation changes alter its source fingerprint. Inspect the printed selections and reasons.

`-Profile full` runs every functional module, including backend tool tests, while
excluding tests tagged `Category=Scale`. `-Profile scale` runs the scale category
separately. Full functional success does not imply scale success. Relevant batch,
pagination and data-access changes select scale verification in `preflight`.

Run local CI when pre-push verification is needed. GitHub PR updates use `quick`;
main pushes use `full`, and scale checks can be selected when relevant.
The shared entry point prints progress and its temporary output directory.
Summaries (`summary-*.json`) use `shinemusic-ci/<checkout-id>/` under the system
temporary directory (`RUNNER_TEMP` on GitHub); backend TRX reports use its `test-results/`
subdirectory. The unified entry point reuses `ShineMusicApi/obj/ci` for isolated builds
so tests can locate repository files. This cache can be removed manually after related
build and test processes exit; the entry point does not automatically delete it.
Windows success still cannot guarantee Linux-specific behavior.

The commands below are the compatible **low-level backend isolation script**, useful
for reproducing failures or explicitly checking the entire main test project. Its
default includes scale tests. It does not run `ToolTests`, all solution builds or
frontend checks and must not be reported as complete GitHub CI. A filtered pass is
only a pass for the selected tests. See the [repository root README](../README.md#提交前-ci-预检)
for the current check classification.

The [CI verification record](CI-Verification.md) provides dated local evidence for
the 2026-12-08 `full`, `scale` and E2E runs, with historical source fingerprints,
times and the actual verification boundaries. Those results do not certify a full
regression of the checkout after these documentation updates, GitHub Ubuntu behavior,
real-account workflows or physical-device acceptance. Generate a new plan after
documentation additions change the source fingerprint.

## Isolated backend execution

Run this script with Windows PowerShell 5.1 or PowerShell 7 from a local checkout:

```powershell
./scripts/Test-Backend.ps1
```

For a Windows verification gate, invoke a separate process so `$LASTEXITCODE`
reliably reports both test failures and setup/cleanup errors. Keep the default
build enabled so this run compiles the current isolated Release test graph:

```powershell
powershell.exe -NoProfile -File .\scripts\Test-Backend.ps1
if ($LASTEXITCODE -ne 0) { throw 'Backend test gate failed.' }
```

Use `-SkipBuild` only after the same current source has successfully built the
isolated Release test project and its dependencies with the same `ArtifactsPath`
and build configuration. An earlier normal API/Worker Release build, or stale
test output from a previous run, is not enough. A standalone test build is:

```powershell
& {
    dotnet build ./ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Isolated Release test build failed.' }
    # The source and output selection must remain unchanged between these commands.
    powershell.exe -NoProfile -File .\scripts\Test-Backend.ps1 -SkipBuild
    if ($LASTEXITCODE -ne 0) { throw 'Backend test gate failed.' }
}
```

Omit `-PostgresPort` to let Docker allocate a free localhost port automatically.
If an explicit port is supplied, that port must be free.

Tests can also run directly, independently of the normal API process:

```powershell
dotnet test ./ShineMusicApi/ShineMusic.Tests/ShineMusic.Tests.csproj
# Or run the backend solution's tests:
dotnet test ./ShineMusicApi/ShineMusic.slnx
```

Use `-TestFilter` to run one test class or scenario set while keeping the same isolated database and cleanup behavior:

```powershell
./scripts/Test-Backend.ps1 -TestFilter 'FullyQualifiedName~ApiEndpointCoverageTests'
./scripts/Test-Backend.ps1 -TestFilter 'FullyQualifiedName~ApiBusinessScenarioTests'
```

Visual Studio Test Explorer uses the same setup. Start the API with F5/Ctrl+F5
or `dotnet run`, and run tests separately. Test builds compile a separate copy
of the application dependency graph; they do not overwrite the API's normal
Debug/Release assemblies. A manually requested normal solution build is still
an application rebuild, so use the test commands when the API is running.

An explicit `SHINEMUSIC_TEST_POSTGRES_CONNECTION` always takes priority and
must target a dedicated `shinemusic_test*` database. If it is absent, database
tests lazily create their own PostgreSQL container, with a random database name,
password, and free localhost port, and remove that container on normal test-host
exit. They never fall back to the development database or require the API to be
started or stopped. Filtered tests that do not use PostgreSQL do not start Docker.

The script requires a running Docker daemon, a local `postgres:16-alpine` image,
the .NET SDK, and both FFmpeg tools. It does not pull container images. On Windows
it discovers Docker on `PATH`, in the standard Program Files installation, or in
the current user's `LocalAppData/Programs/DockerDesktop` installation. An explicit
CLI path can be supplied when discovery is unavailable:

```powershell
./scripts/Test-Backend.ps1 -DockerPath 'C:/path/to/docker.exe' -FfmpegBin 'C:/path/to/ffmpeg/bin'
```

Each script run creates a uniquely named PostgreSQL container and a dedicated
`shinemusic_test_...` database, bound only to `127.0.0.1` on an automatically
allocated port. Use `-PostgresPort` only when a fixed port is needed.
The generated database password is passed through
process environment variables and is not printed or placed in CLI arguments.
Existing process values are restored when the script exits.

The default run builds the isolated Release `ShineMusic.Tests` project and its application
dependencies, then executes that project's tests. It does not build the normal API
or Worker outputs. Use `-SkipBuild` only when a matching current isolated Release
test build is already available with the same output selection.
A uniquely named `backend-isolation-...trx` report is written under
`shinemusic-test-results/<run-id>` in the system temporary directory; `-ResultsDirectory` can select another
directory, with relative paths resolved from the repository root.
Use `-TrxFileName backend-isolation-final.trx` when a fixed report name is needed.

The separate `ToolTests` project covers the C# contract generator and API probe
tools. `Test-Backend.ps1` does not run it; execute it separately when verifying
changes to those tools. These controlled tests need neither Docker nor FFmpeg
and do not connect to the running API:

```powershell
dotnet test ./ShineMusicApi/tools/ToolTests/ToolTests.csproj --configuration Release
```

The unified CI `api` module builds the backend solution and then runs
`ShineMusic.Tests` and `ToolTests` separately with `--no-build`. Both projects
therefore need matching current Release outputs in the same isolated build
location; the standalone test build shown above covers only the main test graph.
Runtime API checks remain separate; see
[the tool instructions](../ShineMusicApi/tools/README.md).

Each test has a 120-second hang timeout. Use `-TestHangTimeoutSeconds` (30 to
3600) when a slower environment needs a different limit. A timeout ends the test
host and fails the run with a diagnostic test sequence; it does not create a
memory dump. This prevents a broken synchronization test from waiting forever.

API and test output directories are isolated automatically in both Debug and
Release. If another local *test* process holds the same test output DLLs, set the .NET SDK
`ArtifactsPath` environment variable to an absolute, separate build directory
for this process before invoking the script. Both build and test use that
directory. Do not use `-SkipBuild` unless that directory already contains the
matching Release outputs.

Finally, the script checks its random ownership label before removing its own
container by ID, then verifies that the ID is no longer present. It never removes
a pre-existing container. A failed cleanup makes an otherwise successful run
fail; if tests already failed, the original error is retained with a cleanup
warning. Docker Desktop itself remains running.
