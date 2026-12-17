# Contributing to Sharpite

If you want to get familiar with Sharpite, run the [HTML demo](docs/contributors/building.md), change its C# greeting, then watch the generated client update. The [contributor guide](docs/contributors/contributing.md) maps changes to source files and tests.

## Start a change

1. Search [existing issues](https://github.com/ShadowNineX/Sharpite/issues). For a new desktop API or a breaking change, sketch the C# and TypeScript calls in a feature request so people can discuss the contract early.
2. Fork the repository, branch from `main` and follow the [build instructions](docs/contributors/building.md). Keep your patch focused on one behavior.
3. Add a regression test for a fix or an example for a new feature. Update app guides in `docs/src/content/` or contributor instructions in `docs/contributors/`. Run the [checks for your change](docs/contributors/contributing.md#choose-a-check).
4. Open a pull request. Describe what changed for the app developer, which platforms you tested and anything you couldn't verify. Include a screenshot for visible changes.

Keep credentials, generated binaries, package caches and personal paths out of reports and commits. Report vulnerabilities through [the private security process](SECURITY.md). Our [code of conduct](CODE_OF_CONDUCT.md) applies to all project spaces. Sharpite uses the [MIT license](LICENSE).
