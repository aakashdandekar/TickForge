# TickForge

Native Linux `.NET 10` (Avalonia + GPU Skia) trading workstation.

## Installation

### Arch Linux (AUR)

```sh
yay -S tickforge
```

### Fedora / RHEL (COPR)

```sh
sudo dnf copr enable <copr-user>/tickforge
sudo dnf install tickforge
```

### Ubuntu (Launchpad PPA)

Requires Ubuntu `noble` (24.04 LTS) or newer (`dotnet-runtime-10.0` is included in Ubuntu's native archive).

```sh
sudo add-apt-repository ppa:<launchpad-user>/tickforge
sudo apt update
sudo apt install tickforge
```

> Replace `<copr-user>` and `<launchpad-user>` with the published COPR and Launchpad usernames once uploaded.

## Usage

Launch **TickForge** from your desktop application menu, or run from a terminal:

```sh
tickforge
tickforge --mode bybit --symbol BTCUSDT
```

Supported CLI flags: `--mode <binance|bybit>`, `--symbol <TICKER>`, `--proxy <URL>`, `--enable-plugins`.

## Packaging & Maintainer Notes

Packaging definitions live under `packages/`:

- **Arch AUR (`packages/Pacman/`):** `PKGBUILD` and `.SRCINFO` (targets GitHub tag `v1.0.0`).
- **Fedora COPR (`packages/RPM/`):** `tickforge.spec` and `build.sh` (enable internet access in COPR Mock settings for NuGet restore, or build an SRPM with `./packages/RPM/build.sh`).
- **Ubuntu Launchpad PPA (`packages/Debian/`):** `debian/` source package and `build.sh` (bundles required `.nupkg` files into `./nupkgs` for Launchpad's offline buildds and runs `dpkg-buildpackage -S -sa` for `dput`).

## License

[Apache-2.0](LICENSE)
