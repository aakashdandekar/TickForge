%global debug_package %{nil}
%global __requires_exclude ^lib(SkiaSharp|HarfBuzzSharp)\\.so.*$
%global _build_id_links none

Name:           tickforge
Version:        1.0.0
Release:        1%{?dist}
Summary:        Native Linux .NET 10 Trading Workstation
License:        Apache-2.0
URL:            https://github.com/aakashdandekar/TickForge
Source0:        %{url}/archive/refs/tags/v%{version}.tar.gz
ExclusiveArch:  x86_64

BuildRequires:  dotnet-sdk-10.0
Requires:       dotnet-runtime-10.0
Requires:       fontconfig
Requires:       freetype
Requires:       libX11
Requires:       libXrandr
Requires:       libXi
Requires:       libXcursor
Requires:       libXext
Requires:       libICE
Requires:       libSM
Requires:       libglvnd-egl
Requires:       libglvnd-glx
Requires:       libwayland-client
Requires:       libxkbcommon

%description
High-performance Avalonia and Skia trading workstation with lock-free
market data engine, DOM ladder, and chart rendering.

%prep
%autosetup -n TickForge-%{version}

%build
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_NOLOGO=1
export HOME=%{_builddir}/dotnet-home
mkdir -p "$HOME"
dotnet publish src/TickForge.App/TickForge.App.csproj -c Release -o "%{_builddir}/%{name}-%{version}-publish"

%install
rm -rf %{buildroot}
install -dm755 %{buildroot}%{_libdir}/%{name}
cp -r --no-preserve=ownership "%{_builddir}/%{name}-%{version}-publish/." %{buildroot}%{_libdir}/%{name}/
rm -f %{buildroot}%{_libdir}/%{name}/TickForge.App %{buildroot}%{_libdir}/%{name}/*.pdb
find %{buildroot}%{_libdir}/%{name}/runtimes -mindepth 1 -maxdepth 1 ! -name 'linux-x64' -exec rm -rf {} +
chmod -R u=rwX,go=rX %{buildroot}%{_libdir}/%{name}

install -dm755 %{buildroot}%{_bindir}
printf '#!/bin/sh\nexec dotnet %s/TickForge.App.dll "$@"\n' '%{_libdir}/%{name}' > %{buildroot}%{_bindir}/%{name}
chmod 755 %{buildroot}%{_bindir}/%{name}

install -Dm644 packages/tickforge.desktop %{buildroot}%{_datadir}/applications/tickforge.desktop
install -Dm644 packages/tickforge.svg %{buildroot}%{_datadir}/icons/hicolor/scalable/apps/tickforge.svg

%files
%license LICENSE
%{_bindir}/%{name}
%{_libdir}/%{name}/
%{_datadir}/applications/tickforge.desktop
%{_datadir}/icons/hicolor/scalable/apps/tickforge.svg

%changelog
* Fri Dec 04 2026 Aakash Dandekar <aakashdandekar2006@gmail.com> - 1.0.0-1
- Initial RPM package for Fedora COPR
