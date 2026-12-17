# Contributing to Sharpite

Start by [building the framework](building.md) and running the sample closest to your change. For setup questions, see [support](../SUPPORT.md). For vulnerabilities, use [private reporting](../SECURITY.md).

## Find the code

| If you are changing | Start here | Also check |
| --- | --- | --- |
| App startup, windows or DI | [Desktop host](../src/Sharpite) | [Window lifetime tests](../tests/Sharpite.Tests/LifetimeTests.cs) |
| JavaScript bindings | [Generator](../src/Sharpite.Generator) | [Generated client tests](../tests/Generator) |
| Messages between a page and C# | [Document](../src/Sharpite/Document.cs) | [TypeBox schema](../web/runtime/protocol.ts) and [bridge tests](../web/runtime/bridge.test.ts) |
| Razor Interop | [Razor host](../src/Sharpite.Razor) | [Framework adapters](../web/razor-interop) and [demo](../samples/Sharpite.RazorInteropDemo) |
| Native behavior | [Native adapters](../native) | [Platform limits](implementation.md) and [desktop test matrix](testing.md) |
| Local development or packaging | [CLI](../src/Sharpite.Cli) and [build targets](../src/Sharpite.Build) | [Template sources](../templates/content) and [package tests](../eng/test-packages.ps1) |

When adding a desktop operation, define the C# behavior, its generated signature and the smallest permission it needs. Exercise both an allowed call and a denied call. Check whether a late result could reach a different page after navigation. Document any platform that cannot provide the operation.

## Choose a check

Run commands from the repository root. Start with the narrowest check for your change.

| Change | Command |
| --- | --- |
| C# or generated clients | `dotnet test --solution Sharpite.slnx` after the initial framework build |
| TypeScript or the bridge | `bun run --cwd web check` and `bun run --cwd web test` |
| React, Vue or Svelte with Razor | `pwsh ./eng/test-razor-interop.ps1` |
| Templates, CLI or packages | `pwsh ./eng/build.ps1 -Test -Pack` |
| Documentation | `bun install --cwd docs --frozen-lockfile` and `bun run --cwd docs build` |

For changes to browser hosting, run the [Chromium checks](chromium.md) as well as the default System checks. The [test matrix](testing.md) describes the release builds and manual desktop checks.

## Open a pull request

Use [the contributor checklist](../CONTRIBUTING.md) and [project conventions](../AGENTS.md). Name the platforms, commands and results in the pull request. Add a screenshot for a visual change and explain any migration a developer needs to make. Keep build artifacts and local test settings out of the patch. Follow the [code of conduct](../CODE_OF_CONDUCT.md).
