#!/usr/bin/env bash
# Packs the plugin API (Codalus.Plugins.Abstractions and Codalus.Plugins.Testing) from a Codalus IDE checkout into
# .ide-packages/, for a plugin API version nuget.org doesn't have yet: restore takes packages from there while the folder
# exists (Directory.Build.props). Delete the folder once Codalus IDE publishes that version.
#   eng/ide-packages.sh ../codalus-ide
set -euo pipefail
ide="${1:?the Codalus IDE checkout}"
here="$(cd "$(dirname "$0")/.." && pwd)"
out="$here/.ide-packages"
mkdir -p "$out"
for project in Codalus.Plugins.Abstractions Codalus.Plugins.Testing; do
  dotnet pack "$ide/src/$project" -c Release -o "$out" -nologo -v q
done
# Restore must not take an older copy of the same version from the global packages folder.
rm -rf "${NUGET_PACKAGES:-$HOME/.nuget/packages}/codalus.plugins.abstractions/$(sed -n 's:.*<PluginApiVersion>\(.*\)</PluginApiVersion>.*:\1:p' "$ide/src/Codalus.Plugins.Abstractions/Codalus.Plugins.Abstractions.csproj")" \
       "${NUGET_PACKAGES:-$HOME/.nuget/packages}/codalus.plugins.testing/$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ide/src/Codalus.Plugins.Testing/Codalus.Plugins.Testing.csproj")"
ls "$out"
