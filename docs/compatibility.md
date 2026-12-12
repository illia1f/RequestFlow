# Compatibility

## Target frameworks

All four RequestFlow packages target `netstandard2.0;net462;net8.0;net10.0`.

| Target | Use |
| --- | --- |
| `net10.0` | Applications targeting .NET 10 |
| `net8.0` | Applications targeting .NET 8 LTS |
| `netstandard2.0` | Libraries and applications that consume .NET Standard 2.0 |
| `net462` | Applications that require an explicit .NET Framework 4.6.2 NuGet asset |

Applications targeting .NET 11 resolve and run on the `net10.0` asset.

## .NET Framework binding redirects

A .NET Framework app may need a binding redirect when a precompiled library or plugin references an older RequestFlow assembly version than the app ships.
To add a redirect to `App.config` or `Web.config`, see [Microsoft's binding redirect instructions](https://learn.microsoft.com/en-us/dotnet/framework/configure-apps/redirect-assembly-versions).

## Package dependencies

- `RequestFlow.Abstractions` has no package dependencies on `net8.0` or `net10.0`. On `netstandard2.0` and `net462`, it depends on `Microsoft.Bcl.AsyncInterfaces` 8.0.0 for streaming contracts, which brings `System.Threading.Tasks.Extensions` 4.5.4 for `ValueTask` transitively.
- `RequestFlow` depends on `RequestFlow.Abstractions` and `Microsoft.Extensions.DependencyInjection.Abstractions`.
- `RequestFlow.Cqrs.Abstractions` depends on `RequestFlow.Abstractions`.
- `RequestFlow.Cqrs` depends on `RequestFlow.Cqrs.Abstractions` and `RequestFlow`.

None of the packages require ASP.NET Core. RequestFlow integrates through `IServiceCollection` and `IServiceProvider`.

## Compiler and build integration

RequestFlow runs registration and validation in-process at startup. There is no analyzer package, compiler plugin, or source generator.

## Trimming and NativeAOT

Trimming and NativeAOT are not supported.

The registration and freeze paths need runtime type metadata and dynamic generic construction:

- `RegisterHandlersFromCallingAssembly()` and the `RegisterHandlersFromAssembly*()` methods scan assemblies.
- `Type.MakeGenericType` closes handlers, stages, and plans.
- `Activator.CreateInstance` builds frozen plans.

`AddHandler<THandler>()` and `AddEventHandler<THandler>()` avoid assembly scanning, but freeze still uses dynamic construction. Manual registration does not enable trimming or NativeAOT.

## Runtime execution

Reflection runs only during registration and startup. Dispatch and event publication use frozen maps with no reflection, LINQ, or locking.
