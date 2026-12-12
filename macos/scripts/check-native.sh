#!/bin/zsh
# Check the same AppKit and SwiftUI sources as the app without fetching model bytes.
set -euo pipefail
cd "${0:A:h:h}"
swift build --target DropSpacePlatform
swift build --product DropSpaceUpdateHelper
swift build --product DropSpaceAgentClient
products="$(swift build --show-bin-path)"
xcrun swiftc -swift-version 6 -strict-concurrency=complete -parse-as-library -whole-module-optimization -typecheck \
  -sdk "$(xcrun --sdk macosx --show-sdk-path)" -target arm64-apple-macosx26.0 \
  -I "$products/Modules" -I Sources/CSQLite -I Sources/CZlib \
  -Xcc "-fmodule-map-file=$products/CSpectrumBuffer.build/module.modulemap" \
  -I Sources/CSpectrumBuffer/include -D DEBUG -module-name DropSpace App/*.swift
