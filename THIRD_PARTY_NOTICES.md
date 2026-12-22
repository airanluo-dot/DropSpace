# Third-party components and license notices

## Optional, independently downloaded NetEase enhancement components

After explicit confirmation, DropSpace can download unchanged official
[BetterNCM 1.3.4](https://github.com/std-microblock/chromatic/tree/1.3.4) and
[InfLink-rs](https://github.com/apoint123/inflink-rs) release artifacts. These
independent GPL-licensed projects run inside the music player and are not
included in DropSpace's executable, linked into its assemblies, or copied as
source. Their upstream source and license notices remain authoritative.
The required Microsoft Visual C++ Redistributable is downloaded separately
from Microsoft and retains Microsoft's software license terms.

DropSpace's original source is licensed under Apache-2.0. The components below retain their own licenses. Most are binary dependencies or build services; explicitly identified renderer source and icon paths are incorporated with their upstream notices. Release binaries may contain redistributable object code from the runtime components identified below.

Versions are the versions pinned by `Directory.Packages.props`, `global.json`, the GitHub Actions workflows, and the installer scripts at the time of this notice. Transitive components remain subject to the notices supplied by their upstream packages.

## Runtime and distributed components

| Component | Use | Upstream | License | Distribution status |
|---|---|---|---|---|
| .NET 10 runtime and base libraries | Self-contained managed runtime | [dotnet/runtime](https://github.com/dotnet/runtime) | MIT, with upstream third-party notices | Object code is bundled by the self-contained publish process; no .NET source is copied into this repository. |
| Microsoft Windows App SDK 2.5.1 | WinUI 3, application lifecycle, deployment, and Windows integration | [Microsoft.WindowsAppSDK NuGet package](https://www.nuget.org/packages/Microsoft.WindowsAppSDK/2.5.1) | Microsoft Software License Terms for the NuGet binary; the package includes its own `NOTICE.txt` | Files binplaced by the package are distributed in the Portable/installed build under Microsoft's distributable-code terms. No Windows App SDK source is copied into this repository. |
| CommunityToolkit.Mvvm 8.4.2 | MVVM source generators and helpers | [CommunityToolkit/dotnet](https://github.com/CommunityToolkit/dotnet) | MIT | Compiled dependency/generator output may be present; upstream source is not vendored. |
| Microsoft.Data.Sqlite 10.0.10 | SQLite ADO.NET provider | [dotnet/efcore](https://github.com/dotnet/efcore) | MIT | Runtime object code is distributed through publish; upstream source is not vendored. |
| Microsoft.Extensions.DependencyInjection 10.0.10 | Dependency injection | [dotnet/runtime](https://github.com/dotnet/runtime) | MIT | Runtime object code may be distributed through publish; upstream source is not vendored. |
| Microsoft.Extensions.Logging 10.0.10 and Logging.Abstractions 10.0.10 | Application logging abstractions and services | [dotnet/runtime](https://github.com/dotnet/runtime) | MIT | Runtime object code may be distributed through publish; upstream source is not vendored. |
| SQLitePCLRaw.bundle_e_sqlite3 2.1.12 and transitive SQLitePCLRaw packages | Native SQLite binding and bundled SQLite engine | [ericsink/SQLitePCL.raw](https://github.com/ericsink/SQLitePCL.raw) | Apache-2.0; SQLite itself is dedicated to the public domain | Native and managed object code is distributed through publish; source is not vendored. |
| fastText engine, commit `1142dc4c4ecbc19cc16eee5cdd28472e689267e6` | Offline CPU whole-track lyric language identification | [facebookresearch/fastText](https://github.com/facebookresearch/fastText/tree/1142dc4c4ecbc19cc16eee5cdd28472e689267e6) | [MIT](docs/licenses/fasttext-engine-MIT.txt) | Native engine object code is bundled for Windows x64. The complete MIT notice is included in each package. |
| Panlingo.LanguageIdentification.FastText.Native 0.8.1, wrapper commit `818f6264e87a2f80f33fbb3906053d95be3812c5` | Pinned native ABI used by DropSpace's small managed adapter | [Panlingo](https://github.com/gluschenko/panlingo/tree/818f6264e87a2f80f33fbb3906053d95be3812c5) | [MIT](docs/licenses/fasttext-panlingo-MIT.txt) | Only the native package is referenced; its Windows x64 `fasttext.dll` is distributed. The full wrapper's unused default ftz is not distributed. |
| fastText `lid.176.bin`, SHA-256 `7e69ec5451bc261cc7844e49e4792a85d7f09c06789ec800fc4a44aec362764e` | Bundled 176-language identification model | [fastText language identification](https://fasttext.cc/docs/en/language-identification.html) | [CC BY-SA 3.0](docs/licenses/fasttext-lid176-CC-BY-SA-3.0.txt) | Original unchanged model by Meta Platforms, Inc. / Facebook AI Research, trained on Wikipedia, Tatoeba and SETimes. Exactly 131,266,198 bytes are embedded in installer, portable and MSIX App delivery; the attribution and complete model license ship with the packages. |

The Windows App SDK binary package uses Microsoft-specific terms even though portions of its upstream source repository are open source. Apache-2.0 applies to DropSpace's own work, not to those Microsoft binaries. The package's permitted redistributable files and bundled third-party notices remain governed by its package license.

fastText model references: Armand Joulin, Edouard Grave, Piotr Bojanowski and Tomas
Mikolov, *Bag of Tricks for Efficient Text Classification* (2016); Armand Joulin,
Edouard Grave, Piotr Bojanowski, Matthijs Douze, Hervé Jégou and Tomas Mikolov,
*FastText.zip: Compressing text classification models* (2016). The original model
is redistributed unchanged under its separate CC BY-SA 3.0 terms; DropSpace's own
code, the MIT engine and the MIT native wrapper retain their separate licenses.

## Music rendering and symbols

- Lyricify Backgrounds at commit `cbef8a667c02a01707c78c7e76dc67d65cf161ed`: selected Direct3D renderer, mesh and shader source under Apache-2.0. The [complete license](src/DropSpace.MusicBackground/ThirdParty/Lyricify/LICENSE.txt) and [upstream attribution and modifications](src/DropSpace.MusicBackground/ThirdParty/Lyricify/UPSTREAM.md) are retained and bundled. Its player and audio-capture services are not incorporated.
- [Framework7 Icons](https://github.com/framework7io/framework7-icons) by Vladimir Kharlampidi, versions 2.3.1 and 5.0.5. Windows uses selected and adapted vector paths. [MIT license](docs/licenses/framework7-icons-MIT.txt) included in the app. [Sources and adaptations](docs/dev/windows-symbols.md).
- Vortice.Direct3D11 3.2.0 and SharpGen.Runtime 2.4.2-beta: MIT-licensed managed graphics/COM bindings, distributed as NuGet object code with upstream package notices.
- System.Drawing.Common 10.0.10: MIT-licensed Windows artwork decoding dependency, distributed as NuGet object code with upstream package notices.

## Build and test dependencies

| Component | Use | License | Distribution status |
|---|---|---|---|
| Microsoft.Windows.SDK.BuildTools 10.0.26100.8249 | Windows SDK packaging/resource build tools | [Microsoft Windows SDK license](https://aka.ms/WinSDKLicenseURL) | Build-time tool; not vendored or shipped as a standalone DropSpace component. |
| Microsoft.Windows.SDK.BuildTools.WinApp 0.5.0 | Windows application build integration | MIT | Build-time NuGet dependency; source is not vendored. |
| Microsoft.NET.Test.Sdk 18.8.1 | Test host | MIT | Test/build-time only. |
| MSTest.TestAdapter and MSTest.TestFramework 4.3.3 | Automated tests | [MIT](https://github.com/microsoft/testfx/blob/main/LICENSE) | Test/build-time only. |
| Inno Setup 7.0.2 | Builds `DropSpaceSetup.exe` and its independent uninstaller | [Inno Setup License](https://jrsoftware.org/files/is/license.txt) | The compiler is downloaded only by the build environment. Generated Setup/uninstaller components remain subject to the Inno Setup License; Inno source is not copied into this repository. |

## GitHub Actions

The workflows call the following external actions. They execute in CI and are not incorporated into DropSpace source or release binaries:

| Action | License |
|---|---|
| `actions/checkout@v6` | MIT |
| `actions/setup-dotnet@v6` | MIT |
| `actions/upload-artifact@v6` | MIT |
| `actions/download-artifact@v7` | MIT |
| `azure/login@v3` | MIT |
| `azure/artifact-signing-action@v2` | MIT |
| `softprops/action-gh-release@v2` | MIT |

## Website components and artwork

The independently built website lists upstream revisions, license texts, font credits and photo sources in [website/_source/src/assets/credits.txt](website/_source/src/assets/credits.txt). Every web build includes the same file at `assets/credits.txt`. These resources are confined to the website.

- React, React DOM, Preact, Scheduler, Motion, Motion Primitives, Cult UI, Border Beam, Distortion Waves and Liquid Glass UI use MIT terms. esbuild is an MIT-licensed build tool. Exact package versions are pinned in the website lockfile.
- React Bits Magnet and Animate UI's RippleButton components retain their respective MIT + Commons Clause terms. They are used as parts of the DropSpace website. Those terms restrict redistribution of the components themselves. The Aceternity UI 3D Card adaptation is covered by the site's free-component project-use terms.
- Inter and Noto Sans SC subsets use the SIL Open Font License 1.1. The sample photographs in the demonstration and film use the Unsplash License. The website uses two Apple macOS Big Sur coastal wallpaper photographs matching the supplied day and night references. The photographs retain their original rights. The silver Mac desktop wallpaper is original procedural artwork. Existing DropSpace logos and the native Mac illustration remain project assets.
- The GitHub mark carries its original MIT notice in the [SVG file](website/_source/src/assets/github-mark.svg). Windows and Apple marks identify platform destinations and belong to their respective owners.

## Source and asset provenance review

- No vendored third-party source tree, generated SDK source, external font, or third-party visual asset was found in `src`, `installer`, `scripts`, `identity`, `tests`, or `.github`.
- The DropSpace icon and its PNG/ICO derivatives were introduced in the project's own implementation history and are covered by the project-level Apache-2.0 policy. Trademark use is addressed separately in [TRADEMARKS.md](TRADEMARKS.md).
- [WinIsland](https://github.com/Eatgrapes/WinIsland) is GPL-3.0 and was reviewed only as a public behavioral and interaction reference. It is not a dependency. No WinIsland source, translated code, control flow, constants, algorithms, assets, or runtime were copied into DropSpace; the audit record is maintained in `DECISIONS.md`.

If a future change incorporates third-party source or assets rather than merely depending on a package, its exact provenance, license text, required notices, and compatibility with Apache-2.0 must be reviewed before merge.

Preview.7 continues to use the QRCoder NuGet package for local QR PNG generation and `System.Security.Cryptography.ProtectedData` for Windows DPAPI-backed identity/peer secrets. Both remain replaceable infrastructure dependencies; neither receives clipboard content or network credentials. Windows.Data.Pdf, Windows.Media.Playback, and Windows.Graphics.Imaging are platform APIs supplied by the target Windows SDK, not vendored third-party code. The reference Cloudflare Worker is first-party repository code and has no runtime dependency in the Windows build.

## Optional local AI lyric translation

- **Tencent Hy-MT3 Q8_0**, Copyright (C) 2026 Tencent, Apache-2.0. [1.8B](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/tree/02969629feae5b30a9c084179517a5de188f8862) and [7B](https://huggingface.co/tencent/Hy-MT3-7B-GGUF/tree/4447cb3fa166b0a9b7219fe942a7fa979ac46423) are optional downloads. The [mirror](https://github.com/airanluo-dot/DropSpace/releases/tag/models-hy-mt3-q8-v1) preserves the original model bytes. Reassemble the five 7B parts in numerical order. Both upstream repositories include the [same license](docs/licenses/tencent-hy-mt3-gguf-LICENSE.txt), SHA-256 `974b62424d5627567283a4808181293e3ea53894cea7e75341d8e9f5f1b874cc`. Neither includes a separate NOTICE file.
- **NVIDIA cuBLAS 13** accompanies the [optional Windows CUDA worker](https://github.com/airanluo-dot/DropSpace/releases/tag/cuda-llama-cpp-v0.5.0-cuda13-win-x64-v2). The archives include NVIDIA's terms in `LICENSE-CUDA.txt` and the worker archive includes `LICENSE-llama.cpp`.
- **llama.cpp v0.5.0**, source commit `7fe450e19305b828c199d602c23a8337aaa1f03b`: MIT license. DropSpace builds Windows CPU, Vulkan and CUDA workers from [the official source](https://github.com/ggml-org/llama.cpp/tree/7fe450e19305b828c199d602c23a8337aaa1f03b). Upstream and bundled vendor notices are embedded with the runtime payload in `LICENSE-llama.cpp`.

### Previous models retained for existing installations

- **Tencent Hy-MT2-1.8B**: Apache-2.0. Model weights are optional, downloaded only with user consent and are not bundled in the app. [Upstream license](https://huggingface.co/tencent/Hy-MT2-1.8B/blob/9a341cd1b679d3efd23b46e847b01745a71ed792/LICENSE.txt).
- **Tencent Hy-MT2-7B-GGUF Q8_0**: Apache-2.0, Copyright (C) 2026 Tencent. Optional model weights are downloaded from the official repository only after explicit user consent and are not bundled in DropSpace. The default remains the 1.8B model. [Pinned upstream license](https://huggingface.co/tencent/Hy-MT2-7B-GGUF/blob/ab8472660ac61fac25f1af43fac2599d52a8a775/LICENSE.txt) (license SHA256 `746750afa6af28fe4f8b326751ad2a40c700d2e5c459c0a1f6a2e76d99ace224`); [pinned model repository](https://huggingface.co/tencent/Hy-MT2-7B-GGUF/tree/ab8472660ac61fac25f1af43fac2599d52a8a775). The Q8_0 payload is 7,981,928,896 bytes, SHA256 `58b3ad55dd6f6fa08c695cddc34fb5f8f708a844f78ae10508071914b0ed67c0`.
- **mradermacher Hy-MT2-1.8B IQ3_S**: third-party quantization of those Tencent weights, offered as the experimental compact download under Apache-2.0. [Pinned model repository](https://huggingface.co/mradermacher/Hy-MT2-1.8B-i1-GGUF/tree/9f5c7d98d8b625800775e6197e55c7ed38f2f33a). The app uses a hash-specific runtime EOS correction; it does not modify or rehost the downloaded weights.
## OpenCC artist orthography dictionary

DropSpace embeds OpenCC's TSCharacters dictionary (Apache-2.0), pinned at commit
`3ac34aa439a9908dd49fa92b5174b46314787ac2`. The unmodified dictionary and license are in
`src/DropSpace.Core/Lyrics/Data/` and embedded in `DropSpace.Core.dll`.
Project: https://github.com/BYVoid/OpenCC .

## Windows music spectrum

The six-band analyzer, capsule spring and bar geometry are C# ports of the
[apple-like-waves reference implementation at d3c91f6](https://github.com/kmgcc/apple-like-waves/tree/d3c91f6ea8b0a4b12ec104e0681ad44d97938d77).
Copyright (c) 2026 apple-like-waves contributors. The [MIT license](docs/licenses/apple-like-waves-MIT.txt) ships with the Windows app.
