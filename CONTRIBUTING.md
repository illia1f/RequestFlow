# Contributing to RequestFlow

## Setup

- .NET 10 SDK (`global.json` pins the major version)
- .NET 8 runtime (tests also run on `net8.0`)
- On Windows, tests also run on .NET Framework (the `net462` target), so the library's oldest build gets tested too. Nothing to install: the 4.8 runtime that ships with Windows runs them.

```
dotnet build
dotnet test
dotnet test --filter "FullyQualifiedName~RequestDispatcherTests"
```

## Before you push

Builds enforce the code style in `.editorconfig` and treat warnings as errors, test projects included. `dotnet format` fixes formatting and unused usings.

CI builds, tests, and packs on Windows. The release workflow publishes from Ubuntu. Tests target net462 only on Windows, so the build job needs a Windows runner.

CI sets `CI=true`, which turns on `ContinuousIntegrationBuild`: debug symbols then record repository paths instead of local machine paths. Locally you only need it to reproduce a packaging problem:

```
dotnet build -c Release -p:CI=true
```

## Rules

- No code from MediatR (commercially licensed since 2025). Shared vocabulary is fine, shared code is not. Use MIT or Apache licensed references.
- No reflection, LINQ, or locking on the dispatch path. Reflection is fine at registration and startup validation.
- Target frameworks and dependencies are fixed. All four `src/` projects target `netstandard2.0;net462;net8.0;net10.0`.

| Project                         | Depends on                                                                                      |
| ------------------------------- | ----------------------------------------------------------------------------------------------- |
| `RequestFlow.Abstractions`      | nothing on `net8.0`/`net10.0`; `Microsoft.Bcl.AsyncInterfaces` on `netstandard2.0` and `net462` |
| `RequestFlow.Cqrs.Abstractions` | `RequestFlow.Abstractions`                                                                      |
| `RequestFlow`                   | `RequestFlow.Abstractions`, `Microsoft.Extensions.DependencyInjection.Abstractions`             |
| `RequestFlow.Cqrs`              | `RequestFlow.Cqrs.Abstractions`, `RequestFlow`                                                  |

## Tests

xUnit, NSubstitute, Shouldly (not FluentAssertions, whose license changed). Names follow `Given_When_Then`:

```csharp
[Fact]
public async Task Given_Null_Request_When_Sending_Request_Then_Throws_Argument_Null_Exception()
```

Fixtures go in a region at the bottom of the file. When a test checks DI registration itself, use a real `ServiceCollection` instead of mocks.

## Commits

Conventional Commits:

```
feat(cqrs): add CQRS contracts, dispatchers, AddCqrs
test: expand request dispatcher coverage
```

## Releases

1. Merge the changes into `main` and prepare the release from a clean checkout.
2. Set the shared version in `src/Directory.Build.props`. Rename `[Unreleased]` in [CHANGELOG.md](CHANGELOG.md) to the version and date, replace its comparison link with one between the release tags, and update the release link in [ROADMAP.md](ROADMAP.md).
3. Run `dotnet restore --force-evaluate` to refresh the benchmark lock files with the new RequestFlow version. Check that the lock file diff only changes what you expect.
4. On Windows, run `dotnet build -c Release --no-restore` and `dotnet test -c Release --no-build` to cover `net462`. Confirm the version and check the release notes with the same script CI uses.

   ```powershell
   $version = dotnet msbuild src/RequestFlow/RequestFlow.csproj -getProperty:Version
   $version
   ./.github/scripts/Get-ReleaseNotes.ps1 -Version $version
   ```

5. Commit as `chore(release): <version>`, including the refreshed lock files.
6. Push the release commit to `main` and run the [release workflow](.github/workflows/release.yml) manually for that commit. Inspect the four packages and their symbol packages in the `release-packages` artifact.
7. Tag the release commit as `v<version>` and push the tag. The release workflow publishes the packages to NuGet and creates the GitHub Release. Confirm that all four packages show the new version on NuGet.org.

## Where to read next

- [docs/getting-started.md](docs/getting-started.md)
- [docs/registration.md](docs/registration.md)
- [docs/lifetimes.md](docs/lifetimes.md)
- [docs/exceptions.md](docs/exceptions.md)
- [ROADMAP.md](ROADMAP.md) for what is planned and what is out of scope

Open an issue before starting anything large.
