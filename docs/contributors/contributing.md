# Contributing to Sharpite

Start by [building the framework](building.md) and running the sample closest to your change. For setup or API questions, [ask in Discussions](https://github.com/ShadowNineX/Sharpite/discussions/new?category=q-a). For vulnerabilities, use [private reporting](../../SECURITY.md).

## Find the code

| If you are changing | Start here | Also check |
| --- | --- | --- |
| App startup, windows or DI | [Desktop host](../../src/Sharpite) | [Window lifetime tests](../../tests/Sharpite.Tests/LifetimeTests.cs) |
| JavaScript bindings | [Generator](../../src/Sharpite.Generator) | [Generated client tests](../../tests/Generator) |
| Messages between a page and C# | [Document](../../src/Sharpite/Document.cs) | [TypeBox schema](../../web/runtime/protocol.ts) and [bridge tests](../../web/runtime/bridge.test.ts) |
| Razor Interop | [Razor host](../../src/Sharpite.Razor) | [Framework adapters](../../web/razor-interop) and [demo](../../samples/Sharpite.RazorInteropDemo) |
| Native behavior | [Native adapters](../../native) | [Platform limits](../src/content/reference/implementation.md) and [desktop test matrix](testing.md) |
| Local development or packaging | [CLI](../../src/Sharpite.Cli) and [build targets](../../src/Sharpite.Build) | [Template sources](../../templates/content) and [package tests](../../eng/test-packages.ps1) |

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

For changes to browser hosting, run the [Chromium checks](../src/content/desktop/chromium.md) as well as the default System checks. The [test matrix](testing.md) describes the release builds and manual desktop checks.

## Test packages before a release

From a checkout with the [build prerequisites](building.md), run `pwsh ./eng/build.ps1 -Test -Pack`. The [package tests](../../eng/test-packages.ps1) create an isolated .NET CLI home and package cache, install the CLI and templates by package ID, and build all seven starters. For a manual test against a source build, [the preview configuration](../../eng/preview.config) maps only Sharpite packages to `artifacts/packages/`.

To check the two optional browser packages, follow [the Chromium build instructions](building.md#compile-the-chromium-helper).

## Publish a version

1. Set the package version in [Directory.Build.props](../../Directory.Build.props) and write `docs/releases/<version>.md` in the same change. The pack step stamps the NuGet packages, npm plugins and template dependencies with this version. The workflow adds the versioned registry links.
2. Wait for [Desktop CI](../../.github/workflows/desktop.yml) on `main`. Windows and Linux install the same release candidate archives. The tests verify each starter's registry references before substituting the unpublished npm archives for the test install only.
3. Run [Publish to npm, NuGet and GitHub](../../.github/workflows/publish.yml) on that commit. Enter the exact version without a `v` prefix and the NuGet username that owns the trusted publishing policy. Both npm packages must allow direct publishing by `ShadowNineX/Sharpite`, workflow `publish.yml`, environment `release`.
4. The workflow verifies the public npm versions and SHA-512 hashes before pushing NuGet packages. It waits up to 45 minutes for all six NuGet packages, checks both registries against the commit, then creates `v<version>` and the matching GitHub release. Prereleases use the npm `next` tag and a GitHub prerelease.

If publication or indexing fails, rerun the failed job on the original workflow run. Existing versions must match the tested artifacts. Stop on any checksum or source mismatch. Never move a published tag to a new build.

Run `pwsh ./eng/test-release.ps1` to exercise the release checks offline without publishing.

## Open a pull request

Use [the contributor checklist](../../CONTRIBUTING.md) and [project conventions](../../AGENTS.md). Name the platforms, commands and results in the pull request. Add a screenshot for a visual change and explain any migration a developer needs to make. Keep build artifacts and local test settings out of the patch. Follow the [code of conduct](../../CODE_OF_CONDUCT.md).
