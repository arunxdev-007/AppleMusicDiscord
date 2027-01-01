#!/usr/bin/env bash
# Rebuild the review artifacts on Linux with Mono 6.12, curl, unzip and SHA-256.
# Optional arguments are a captured v3.1.0 JSON, its official installer and a release list.
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d)
echo "Compiler workspace: $work"
package() {
    local name=$1 version=$2 expected=$3
    local archive="$work/$name.zip"
    if [[ -v NUGET_CACHE_DIR && -n "$NUGET_CACHE_DIR" ]]; then
        cp "$NUGET_CACHE_DIR/$name.zip" "$archive"
    else
        curl -fsSL --proto '=https' --proto-redir '=https' --max-time 180 \
          "https://api.nuget.org/v3-flatcontainer/$name/$version/$name.$version.nupkg" -o "$archive"
    fi
    echo "$expected  $archive" | sha256sum -c -
    unzip -q "$archive" -d "$work/$name"
}
package microsoft.net.compilers.toolset 4.8.0 37333f4f1e2ce55e621355d6da651dc23d4cb5f94a8f76b9478816e87f110ad9
package microsoft.netframework.referenceassemblies.net48 1.0.3 8a7e348538e7eb91351696911689f49e3d4f63f8bab517432bbe159b8b1104a2
csc(){
  local net="$work/microsoft.netframework.referenceassemblies.net48/build/.NETFramework/v4.8"
  mono "$work/microsoft.net.compilers.toolset/tasks/net472/csc.exe" /noconfig /nologo /langversion:5 /nostdlib+ /deterministic+ /optimize+ /r:"$net"/{mscorlib,System,System.Core,System.Drawing,System.Windows.Forms,Microsoft.CSharp,System.Web.Extensions,WindowsBase,UIAutomationClient,UIAutomationTypes}.dll "$@"
}
mkdir -p dist
csc /target:winexe /win32icon:app.ico /out:dist/AppleMusicDiscord.exe Program.cs Updates.cs Paths.cs Output.cs Activity.cs Preview.cs Quality.cs QualityDialog.cs
csc /target:winexe /win32icon:app.ico /out:dist/AppleMusicDiscord-Setup.exe /resource:dist/AppleMusicDiscord.exe,Player Setup.cs Paths.cs
csc /main:Tests /out:dist/Tests.exe Program.cs Updates.cs Paths.cs Output.cs Activity.cs Preview.cs Quality.cs QualityDialog.cs Tests.cs
mono dist/Tests.exe "$@"
mono dist/AppleMusicDiscord-Setup.exe --verify dist/AppleMusicDiscord.exe
if mono dist/AppleMusicDiscord-Setup.exe --verify dist/Tests.exe; then exit 1; else test $? = 2; fi
echo "PASS setup entry point accepted player and rejected unrelated executable."
sha256sum dist/AppleMusicDiscord*.exe
