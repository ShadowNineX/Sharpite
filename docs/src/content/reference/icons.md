# Application icons

Generate desktop icons from one image with the Sharpite CLI.

```sh
sharpite icons app-icon.png --output generated-icons --name myapp
```

Choose a new output directory. The command accepts a non-interlaced, 8-bit RGB or RGBA PNG up to 4096 × 4096 pixels and 96 MiB. Export indexed, grayscale, 16-bit or interlaced images as 8-bit RGBA first. A 1024 × 1024 source gives the largest macOS icon full resolution.

Use a square source or choose how to fit a rectangle. `--fit contain` centers the full image with transparent padding. `--fit cover` fills the square with a centered crop.

Pass a self-contained `.svg` of up to 4 MiB on Windows, Linux or macOS. Use a valid SVG namespace and set a `viewBox` or explicit dimensions. Sharpite scales the vector artwork to a 1024-pixel canvas and preserves transparency. Use shapes or embedded artwork for portable results, and convert font-dependent text to paths if each machine needs to produce the same image.

```sh
sharpite icons app-icon.svg --output generated-icons
```

For a repository that shares icon configuration, pass a JSON manifest of up to 64 KiB. Set `default` to the source image. Relative paths start at the manifest directory, so the same command works from another working directory. Desktop generation uses the `default` field and ignores mobile-specific fields.

```json
{
  "default": "artwork/app-icon.png"
}
```

```sh
sharpite icons icons.json --output generated-icons
```

| Output | Sizes in pixels |
| --- | --- |
| `icon.ico` | 16, 24, 32, 48, 64, 128, 256 |
| `icon.icns` | 16 through 1024, including high-resolution variants |
| `hicolor/<size>x<size>/apps/myapp.png` | 16, 24, 32, 48, 64, 128, 256, 512, 1024 |

`--name` defaults to `app` and accepts ASCII letters, numbers, periods, underscores and hyphens.

Repeat `--png` (or `-p`) to generate only the requested PNG sizes. Request up to 32 distinct sizes from 1 to 1024 pixels. Each file is named after its dimensions, such as `64x64.png`.

```sh
sharpite icons banner.png -o custom-icons --fit contain --png 64 --png 128
```

Point the Windows application project icon and Windows installer manifest at `icon.ico`, and the macOS bundle manifest's `icon` at `icon.icns`. For Debian, RPM, Arch and AppImage manifests, set `icon` to the generated `hicolor` directory and use the package name as `--name`. Packaging installs the matching sizes under `usr/share/icons/hicolor` and uses the 256-pixel image as a pixmaps fallback. A path to a single PNG remains supported. Paths in manifests are relative to the manifest. See [publishing](publishing.md) for the corresponding package settings. Generating icons does not change the project or install files by itself.
