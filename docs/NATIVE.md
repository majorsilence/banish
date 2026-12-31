# Native (AOT) build of the agent and command line

Every release has a second Linux build of `banish-agent` and `banish`, compiled ahead of time to native code. It complements
the standard build for machines that only run the agent and are short of memory. If unsure, use the standard build.
`banish-api` has no native build: Blazor Server does not support it.

## Install

It needs glibc 2.34 or newer (Debian 12, Ubuntu 22.04, RHEL 9), on x64 or arm64; not musl (Alpine).

* `banish-native_<version>_amd64.deb` or `banish-native-<version>.x86_64.rpm` (or `arm64` / `aarch64`), then as usual: review
  `/etc/banish/banish.json` and `sudo systemctl enable --now banish-agent`.
* `banish-<version>-linux-x64-native.tar.gz`: unpack it anywhere, keep `libe_sqlite3.so` beside the programs, and run
  `banish install`.

### Switching from the standard package

The two packages conflict, so one replaces the other. The configuration and the database stay, and you can switch back the
same way. Enable the service again afterwards.

```sh
# Debian, Ubuntu
sudo dpkg -r banish && sudo dpkg -i banish-native_<version>_amd64.deb
# Fedora, RHEL (with rpm -e instead, an edited banish.json is renamed to banish.json.rpmsave)
sudo dnf swap --nogpgcheck banish ./banish-native-<version>.x86_64.rpm

sudo systemctl enable --now banish-agent
```

Before switching, check that `Store:Provider` is `Sqlite` or `Api`, and that this machine does not run `banish-api`.

## Build it yourself

```sh
# needs the .NET 10 SDK, clang (or add -p:CppCompilerAndLinker=gcc) and the zlib headers
dotnet publish src/Majorsilence.Banish.Agent -c Release -r linux-x64 -p:BanishNative=true -o out
dotnet publish src/Majorsilence.Banish.Cli   -c Release -r linux-x64 -p:BanishNative=true -o out
packaging/test-native.sh out
```

Build on the target's architecture. The `.dbg` and `.pdb` files are only for debugging.

## Compared with the standard build

Measured once on one x64 machine in an Ubuntu 24.04 container, with the same seven rules and bans:

| | Standard | Native |
|---|---|---|
| `banish-agent` file | 63 MB | 10 MB (+ 1.5 MB `libe_sqlite3.so`) |
| Memory (RSS) | 173 MB | 31 MB |
| Service ready after (before 0.3.0 stopped watching the whole disk) | 1.7 s | 0.7 s |
| Matching log lines, complex rule | 196,000 lines/s | 33,000 lines/s |
| Matching log lines, simple rule | 567,000 lines/s | 191,000 lines/s |

Matching is slower because .NET compiles regular expressions at run time, which a native program cannot do.

## What is different

* `Store:Provider` can be `Sqlite` or `Api`. PostgreSQL, SQL Server and MySQL need the standard build, or an agent that goes
  through `banish-api`.
* `banish user` and `banish apikey` need the standard build.
* Windows is not supported (the firewall provider uses COM through `dynamic`). macOS has not been tried.

The SQLite file is the same: either build, and `banish-api`, can open a database made by the other.

## Keeping it working

* The libraries the agent uses are marked `IsAotCompatible`, so an ordinary build fails on code that would not work natively.
  Entity Framework Core belongs in `Majorsilence.Banish.Hosting.Ef`, never in `Majorsilence.Banish.Hosting`.
* `Majorsilence.Banish.Store.Sqlite` is the store without EF Core. When you add an EF migration, add its id and SQL to
  `SqliteSchema`; a test compares the two schemas, and another runs every operation against both stores.

## Next steps

* `banish user` and `banish apikey` on SQLite without EF Core.
* PostgreSQL through plain Npgsql, which supports native builds.
* The Windows firewall through generated COM interop.
