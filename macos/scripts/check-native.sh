#!/bin/zsh
# Check the same AppKit and SwiftUI sources as the app without fetching model bytes.
set -euo pipefail
cd "${0:A:h:h}"
packageFlags=()
if [[ "${1:-}" == "--review-windows" ]]; then
  packageFlags=(-Xswiftc -DDROPSPACE_WINDOW_REVIEW)
fi
swift build "${packageFlags[@]}" --target DropSpacePlatform
swift build "${packageFlags[@]}" --product DropSpaceUpdateHelper
swift build "${packageFlags[@]}" --product DropSpaceAgentClient
products="$(swift build --show-bin-path)"
compilerFlags=(
  -swift-version 6 -strict-concurrency=complete -parse-as-library
  -sdk "$(xcrun --sdk macosx --show-sdk-path)" -target arm64-apple-macosx26.0
  -I "$products/Modules" -I Sources/CSQLite -I Sources/CZlib
  -Xcc "-fmodule-map-file=$products/CSpectrumBuffer.build/module.modulemap"
  -I Sources/CSpectrumBuffer/include -D DEBUG -module-name DropSpace
)
if [[ "${1:-}" == "--review-windows" ]]; then
  app="$PWD/build/Review.app/Contents"
  mkdir -p "$app/MacOS" "$app/Resources"
  xcrun swiftc "${compilerFlags[@]}" -j 3 -D DROPSPACE_WINDOW_REVIEW App/*.swift \
    scripts/ReviewWindows.swift scripts/ReviewClipboard.swift scripts/ReviewAgent.swift \
    "$products"/{DropSpaceCore,DropSpaceInfrastructure,DropSpacePlatform,CSpectrumBuffer}.build/*.o \
    -lsqlite3 -lz -o "$app/MacOS/DropSpace"
  python3 scripts/review-windows.py
else
  xcrun swiftc "${compilerFlags[@]}" -whole-module-optimization -typecheck App/*.swift
fi
