# Contributing to Sharpite

Start by [building the framework](building.md) and running the sample closest to your change. For setup or API questions, [ask in Discussions](https://github.com/ShadowNineX/Sharpite/discussions/new?category=q-a). For vulnerabilities, use [private reporting](../../SECURITY.md).

## Find the code

| If you are changing | Start here | Also check |
| --- | --- | --- |
| App startup, windows or DI | [Desktop host](../../src/Sharpite) | [Window lifetime tests](../../tests/Sharpite.Tests/LifetimeTests.cs) |
| JavaScript bindings | [Generator](../../src/Sharpite.Generator) | [Generated client tests](../../tests/Generator) |
| Messages between a page and C# | [Document](../../src/Sharpite/Document.cs) | [TypeBox schema](../../web/runtime/protocol.ts) and [bridge tests](../../web/runtime/bridge.test.ts) |
| Razor Interop | [Razor host](../../src/Sharpite.Razor) | [Framework adapters](../../web/razor-interop) and [demo](../../samples/Sharpite.RazorInteropDemo) |
| Native behavior | [Rust adapters](../../rust/README.md) | [Platform limits](../src/content/reference/implementation.md) and [desktop test matrix](testing.md) |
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

Push a new `vMAJOR.MINOR.PATCH` tag on a commit already on `main`. The tag supplies the version for NuGet, npm, the CLI, both Chromium runtimes and every template dependency. No version file edit or manual publish step is needed.

For example, to release `0.1.7` from the current remote main branch, first review the commit and any optional `docs/releases/0.1.7.md` notes. Then run

```sh
git fetch origin main
git tag v0.1.7 origin/main
git push origin v0.1.7
```

**Pushing the tag publishes packages.** A prerelease tag such as `v0.1.7-rc.1` publishes a NuGet prerelease, uses npm's `next` tag and creates a GitHub prerelease. The public guides keep the latest stable version.

To check a version without publishing, run `gh workflow run publish.yml --ref main -f dry_run_tag=v0.1.7-rc.1`. This runs [Desktop CI](../../.github/workflows/desktop.yml) with the proposed version. It skips registry uploads, Git tag and release creation, and Pages deployment.

The [release workflow](../../.github/workflows/publish.yml) builds and tests the tagged commit. Windows and Linux install the same release archives before publication. Trusted publishing uses `ShadowNineX/Sharpite`, workflow `publish.yml` and environment `release`. The workflow checks both npm SHA-512 hashes, publishes the NuGet packages, waits up to 45 minutes for all six to be listed and verifies both registries against the commit before creating the GitHub release on the existing tag. It includes versioned registry links and uses GitHub's generated changes when `docs/releases/<version>.md` is absent.

If publication or indexing fails, rerun the failed job on the original workflow run. Existing versions must match the tested artifacts. Stop on any checksum or source mismatch. Never move a published tag to a new build.

Run `pwsh ./eng/test-release.ps1` to exercise the release checks offline without publishing.

## Open a pull request

Use [the contributor checklist](../../CONTRIBUTING.md) and [project conventions](../../AGENTS.md). Name the platforms, commands and results in the pull request. Add a screenshot for a visual change and explain any migration a developer needs to make. Keep build artifacts and local test settings out of the patch. Follow the [code of conduct](../../CODE_OF_CONDUCT.md).
