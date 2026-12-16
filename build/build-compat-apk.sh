#!/usr/bin/env bash
# Build the channel-specific Core and Android boundary against 0.3.1 and reuse its unmodified runtime.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
source build/android-env.sh
tools="$ANDROID_SDK_ROOT/build-tools/$ANDROID_BUILD_TOOLS_VERSION"
sdk="$DOTNET_ROOT/packs/Microsoft.Android.Sdk.Linux/35.0.7/tools"
objcopy="$sdk/Linux/binutils/bin/llvm-objcopy"
upstream=artifacts/upstream
out="${JUNIMOGATE_COMPAT_OUTPUT:-artifacts/channel245}"
mkdir -p "$upstream" "$out" artifacts/nuget
stage="$(mktemp -d artifacts/compat-build.XXXXXX)"
trap 'rm -rf -- "$stage"' EXIT

fetch() {
  local asset="$1" file="$2" digest="$3"
  if [[ ! -f "$file" ]]; then
    curl -fsSL --retry 3 "https://github.com/leontismaro/JunimoGate/releases/download/v0.3.1/$asset" -o "$stage/download"
    echo "$digest  $stage/download" | sha256sum -c -
    mv "$stage/download" "$file"
  fi
  echo "$digest  $file" | sha256sum -c -
}
fetch JunimoGate-0.3.1-arm64.apk "$upstream/original.apk" \
  49bcce760ceda4b9080237000f713cfbd9485e5b237be4c38ed8b95b522295b4
openal=openal-soft-1.24.3.4-corresponding-source.tar.gz
fetch "$openal" "$upstream/$openal" cc1bfea7248072013ae81d8c8cffa32d6bfe2a1af21ff7694c4fd25eccc1a85f
"$tools/apksigner" verify "$upstream/original.apk"

dotnet build src/JunimoGate.Android -c Release -m:1 -p:JunimoGateChannel245=true \
  -p:ContinuousIntegrationBuild=true -p:PathMap="$root=/_/junimogate" \
  -p:AndroidSdkDirectory="$ANDROID_SDK_ROOT" -p:JavaSdkDirectory="$JAVA_HOME"
android=src/JunimoGate.Android/bin/Release/net9.0-android35.0/JunimoGate.Android.dll
core=src/JunimoGate.Core/bin/Release/net9.0/JunimoGate.Core.dll
app="$stage/JunimoGate.App.dll"
unzip -p "$upstream/original.apk" lib/arm64-v8a/lib_JunimoGate.App.dll.so > "$stage/base.so"
"$objcopy" --dump-section "payload=$stage/base.dll" "$stage/base.so" "$stage/unused.so"
dotnet run --project tools/JunimoGate.CompatSettings -c Release -- "$stage/base.dll" "$android" "$app"
for dll in "$android" "$core" "$app"; do
  # llvm-objcopy needs a second pass to align a newly added section.
  "$objcopy" --add-section "payload=$dll" "$sdk/dsostubs/android-arm64/libarchive-dso-stub.so" "$stage/stub.so"
  "$objcopy" --set-section-alignment payload=16384 "$stage/stub.so" "$stage/lib_${dll##*/}.so"
done
python3 build/package-compat-apk.py assemble "$stage" "$tools" "$android" "$core" "$app"
"$tools/zipalign" -P 16 -f 4 "$stage/unsigned.apk" "$stage/aligned.apk"

rm -f -- "$stage/unsigned.apk"

# Retain a development key only in the ignored local toolchain for subsequent local updates.
umask 077
keys="$JUNIMOGATE_TOOLCHAINS_DIR/channel245-signing"
mkdir -p "$keys"
if [[ ! -e "$keys/dev.p12" ]]; then
  if [[ -n "${JUNIMOGATE_REQUIRE_SIGNER:-}" ]]; then
    echo "Missing expected update key" >&2
    exit 1
  fi
  openssl rand -hex 32 > "$keys/password"
  keytool -genkeypair -keystore "$keys/dev.p12" -storetype PKCS12 \
    -storepass:file "$keys/password" -alias compat -keyalg RSA -keysize 3072 \
    -validity 3650 -dname "CN=Unofficial JunimoGate channel 245 test"
fi
apk=JunimoGate-0.3.1-AI-arm64.apk
"$tools/apksigner" sign --ks "$keys/dev.p12" --ks-pass "file:$keys/password" \
  --v4-signing-enabled false --out "$stage/$apk" "$stage/aligned.apk"
"$tools/zipalign" -c -P 16 4 "$stage/$apk"
python3 build/package-compat-apk.py verify "$stage" "$tools" "$android" "$core" "$app"
if [[ -n "${JUNIMOGATE_REQUIRE_SIGNER:-}" ]]; then
  "$tools/apksigner" verify --print-certs "$stage/$apk" > "$stage/certs"
  grep -Fx "Signer #1 certificate SHA-256 digest: $JUNIMOGATE_REQUIRE_SIGNER" "$stage/certs"
fi
cp "$upstream/$openal" "$out/"
mv "$stage/$apk" "$stage/verification.json" "$out/"
(cd "$out" && sha256sum "$apk" "$openal" > SHA256SUMS)
cat "$out/SHA256SUMS"
