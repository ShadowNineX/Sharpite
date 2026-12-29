# Private GTK4 managed fixture

Run this Linux fixture inside a private X11 or Wayland session with its own
D-Bus session and XDG directories. It needs the repository's .NET and Bun web
build prerequisites, the GTK4 and WebKitGTK 6 development packages, and the same
native build tools as `eng/test-gtk4.sh`.

From the repository root, build the private library and the fixture:

```sh
host=$(rustc -vV | sed -n 's/^host: //p')
build="$PWD/artifacts/gtk4-managed-fixture"
cargo build --locked --release --manifest-path rust/gtk4/Cargo.toml \
  --target "$host" --target-dir "$build/native" --features managed-fixture
dotnet build rust/gtk4/managed_fixture/ManagedFixture.csproj -c Release -o "$build/app"
timeout -k 5s 45s dotnet "$build/app/ManagedFixture.dll" \
  "$build/native/$host/release/libsharpite_gtk4_lifecycle.so"
```

The fixture uses the normal Sharpite app builder, generated bindings and
embedded HTML assets. Its private native resolver selects the explicit GTK4
library for this process. The fixture ABI imports cover startup with default
asset handling. The project omits the startup icon and defines no tray or menu.
