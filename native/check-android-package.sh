#!/bin/bash
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 The SharpIsoTerm contributors
#
# Builds an Android app on the package alone and checks that the native library in its APK is
# Android's, for each 64-bit ABI: NuGet can pick the Linux one instead (issue #16), which Android
# can't load, and the self-test app doesn't show it, as it references the project.
#   native/check-android-package.sh FOLDER VERSION     (the folder with SharpIsoTerm.VERSION.nupkg)
# Needs the .NET SDK with the android workload.
set -euo pipefail
DIR=$(cd "${1:?usage: native/check-android-package.sh FOLDER VERSION}" && pwd)
VERSION=${2:?usage: native/check-android-package.sh FOLDER VERSION}
W=$(mktemp -d "${TMPDIR:-/tmp}/isoterm-android.XXXXXX")
trap 'rm -rf "$W"' EXIT
check() {  # check RID ABI
  local d=$W/$1 apk  # the packages outside it: the Android SDK takes every .so under an app's folder
  mkdir "$d"
  printf '<configuration><packageSources><add key="pack" value="%s" /></packageSources></configuration>\n' "$DIR" > "$d/nuget.config"
  echo "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><RestorePackagesPath>$W/packages-$1</RestorePackagesPath><TargetFramework>net10.0-android</TargetFramework><RuntimeIdentifier>$1</RuntimeIdentifier><SupportedOSPlatformVersion>23</SupportedOSPlatformVersion><ApplicationId>com.agopenweb.isostack_pack</ApplicationId></PropertyGroup><ItemGroup><PackageReference Include=\"SharpIsoTerm\" Version=\"$VERSION\" /></ItemGroup></Project>" > "$d/app.csproj"
  echo 'public static class App { public static int Version() => SharpIsoTerm.Interop.IsoShim.isoshim_version(); }' > "$d/App.cs"
  (cd "$d" && dotnet build -c Release > build.log 2>&1) || { grep -E "error|Error" "$d/build.log" | sort -u | head -10; echo "FAIL: $1: no app" >&2; return 1; }
  apk=$(find "$d/bin" -name '*-Signed.apk' | head -1)
  unzip -q -j "$apk" "lib/$2/libisoshim.so" -d "$d" || { echo "FAIL: $2: no libisoshim.so in the APK" >&2; return 1; }
  # The library's own list of what it needs: libc.so on Android, libc.so.6 on Linux.
  if LC_ALL=C grep -a -q 'libc\.so\.6' "$d/libisoshim.so" || ! LC_ALL=C grep -a -q 'libc\.so' "$d/libisoshim.so"; then
    echo "FAIL: $2: the APK has the Linux library" >&2; return 1
  fi
  echo "$2: the APK has the Android library"
}
check android-arm64 arm64-v8a & A=$!
check android-x64 x86_64 & B=$!
BAD=0
wait $A || BAD=1
wait $B || BAD=1
exit $BAD
