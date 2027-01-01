#!/bin/bash
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 The SharpIsoTerm contributors
#
# The complete package of a release, on a Mac: CI builds nothing for macOS or iOS while GitHub is
# short of macOS runners, so its release has no libraries for them. This builds those from the tag
# (a clean checkout in a temporary folder, not this working tree), takes the Linux, Windows and
# Android ones CI released, tests, and packs them all.
#   native/pack-apple.sh vX.Y.Z
# Into build-release/vX.Y.Z/: SharpIsoTerm.X.Y.Z-apple.nupkg (every platform; a version of its own,
# as NuGet's cache would mix up two packages called X.Y.Z), isoshim-osx.zip, isoshim-ios-arm64.zip,
# isoshim-iossimulator.zip and SHA256SUMS-apple. Uploads nothing: it prints the command that does.
# Needs Xcode, CMake, Ninja, gh, and the .NET 10 SDK with the ios and android workloads.
set -euo pipefail
TAG=${1:?usage: native/pack-apple.sh vX.Y.Z}
[[ $TAG =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "not a release tag: $TAG" >&2; exit 2; }
[ "$(uname)" = Darwin ] || { echo "only on a Mac" >&2; exit 2; }
REPO=$(cd "$(dirname "$0")/.." && pwd)
VERSION=${TAG#v}-apple
OUT=$REPO/build-release/$TAG
[ ! -e "$OUT" ] || { echo "$OUT exists: move it away first" >&2; exit 1; }
cd "$REPO"
git fetch -q origin "refs/tags/$TAG:refs/tags/$TAG"
W=$(mktemp -d "${TMPDIR:-/tmp}/isoterm-pack.XXXXXX")
S=$W/src
trap 'git -C "$REPO" worktree remove --force "$S" 2>/dev/null || true; rm -rf "$W"' EXIT
git worktree add -q --detach "$S" "$TAG"
echo "--- $TAG ($(git -C "$S" rev-parse --short HEAD)) in $W"

# In the log's place on failure: its end.
run() {  # run NAME COMMAND...
  local log=$W/$1.log; shift
  "$@" > "$log" 2>&1 || { tail -40 "$log"; echo "FAIL: $*" >&2; return 1; }
}
all() {  # waits for every background job; fails if one did
  local bad=0 p
  for p in $(jobs -p); do wait "$p" || bad=1; done
  [ $bad = 0 ] || exit 1
}

echo "--- the released libraries, and macOS, iOS and the simulator's built here"
mkdir "$W/ci"
gh release download "$TAG" -D "$W/ci" -p 'isoshim-linux-*.zip' -p isoshim-win-x64.zip -p isoshim-android.zip -p SHA256SUMS
(cd "$W/ci" && grep -E ' \*?isoshim-(linux-x64|linux-arm64|win-x64|android)\.zip$' SHA256SUMS > sums && [ "$(wc -l < sums)" -eq 4 ] && shasum -a 256 -c sums)
for l in linux-x64 linux-arm64; do mkdir -p "$S/native/build-$l"; unzip -q -j "$W/ci/isoshim-$l.zip" libisoshim.so -d "$S/native/build-$l"; done
mkdir -p "$S/native/build-windows"; unzip -q -j "$W/ci/isoshim-win-x64.zip" isoshim.dll -d "$S/native/build-windows"
for abi in arm64-v8a armeabi-v7a x86_64; do
  mkdir -p "$S/native/build-android-$abi"
  unzip -q -j "$W/ci/isoshim-android.zip" "$abi/libisoshim.so" -d "$S/native/build-android-$abi"
done
# Three builds at once, a third of the cores each.
export CMAKE_BUILD_PARALLEL_LEVEL=$(( ($(sysctl -n hw.ncpu) + 2) / 3 ))
for t in mac ios ios-simulator; do run "build-$t" "$S/native/build.sh" $t & done
all

echo "--- the self-test on this Mac, and the package"
run selftest-build dotnet build "$S/dotnet/console" -c Release
(cd "$S/dotnet/console" && run selftest dotnet run -c Release --no-build && grep -q "ALL PASS" "$W/selftest.log" && echo "self-test: ALL PASS") &
run pack dotnet pack "$S/dotnet/SharpIsoTerm" -c Release -o "$W/out" -p:Version="$VERSION" -p:ValidateXcodeVersion=false &
all
PKG=$W/out/SharpIsoTerm.$VERSION.nupkg
unzip -Z1 "$PKG" > "$W/contents.txt"
for f in runtimes/osx/native/libisoshim.dylib runtimes/ios-arm64/native/libisoshim-all.a runtimes/iossimulator/native/libisoshim-all.a \
         runtimes/linux-x64/native/libisoshim.so runtimes/linux-arm64/native/libisoshim.so runtimes/win-x64/native/isoshim.dll \
         lib/net10.0/SharpIsoTerm.dll lib/net10.0-ios lib/net10.0-android buildTransitive/SharpIsoTerm.targets THIRD-PARTY-NOTICES.txt; do
  grep -q "$f" "$W/contents.txt" || { echo "missing: $f" >&2; exit 1; }
done
unzip -q "$PKG" 'lib/net10.0-android*/SharpIsoTerm.aar' -d "$W/aar"
unzip -Z1 "$W"/aar/lib/*/SharpIsoTerm.aar > "$W/aar.txt"
for abi in arm64-v8a armeabi-v7a x86_64; do
  grep -q "jni/$abi/libisoshim.so" "$W/aar.txt" || { echo "missing in the .aar: $abi" >&2; exit 1; }
done

echo "--- apps on the package alone: one run here, one linked for the iOS simulator, Android ones with its library"
mkdir -p "$W/mac" "$W/sim"
for d in mac sim; do
  printf '<configuration><packageSources><add key="pack" value="%s" /></packageSources></configuration>\n' "$W/out" > "$W/$d/nuget.config"
done
ref="<ItemGroup><PackageReference Include=\"SharpIsoTerm\" Version=\"$VERSION\" /></ItemGroup>"
common='<OutputType>Exe</OutputType><RestorePackagesPath>packages</RestorePackagesPath>'  # not the user's cache
echo "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>$common<TargetFramework>net10.0</TargetFramework></PropertyGroup>$ref</Project>" > "$W/mac/app.csproj"
echo 'System.Console.WriteLine("isoshim " + SharpIsoTerm.Interop.IsoShim.isoshim_version());' > "$W/mac/Program.cs"
echo "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>$common<TargetFramework>net10.0-ios</TargetFramework><RuntimeIdentifier>iossimulator-arm64</RuntimeIdentifier><SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion><ApplicationId>com.agopenweb.isostack-pack</ApplicationId><ValidateXcodeVersion>false</ValidateXcodeVersion><ValidateSceneManifest>false</ValidateSceneManifest></PropertyGroup>$ref</Project>" > "$W/sim/app.csproj"
echo 'return SharpIsoTerm.Interop.IsoShim.isoshim_version();' > "$W/sim/Program.cs"
(run app-mac dotnet run --project "$W/mac/app.csproj" && grep '^isoshim ' "$W/app-mac.log") &
(run app-sim dotnet build "$W/sim/app.csproj" && echo "iOS simulator app: linked") &
"$REPO/native/check-android-package.sh" "$W/out" "$VERSION" &
all

mkdir -p "$OUT"
cp "$PKG" "$OUT/"
zipit() { zip -j -q "$OUT/isoshim-$1.zip" "$2" "$S/native/isoshim.h" "$S/LICENSE" "$S/THIRD-PARTY-NOTICES.txt"; }
zipit osx "$S/native/build-mac/libisoshim.dylib"
zipit ios-arm64 "$S/native/build-ios/libisoshim-all.a"
zipit iossimulator "$S/native/build-ios-simulator/libisoshim-all.a"
(cd "$OUT" && shasum -a 256 -- * > "$W/sums" && mv "$W/sums" SHA256SUMS-apple)
ls -l "$OUT"
echo "To add them to the release: gh release upload $TAG $OUT/*"
