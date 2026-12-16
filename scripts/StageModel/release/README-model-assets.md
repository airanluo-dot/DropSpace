# Hy-MT3 Q8_0 for DropSpace

Official Tencent GGUF weights, mirrored byte for byte for the optional Windows translator.
The 1.8B model is one file. For the 7B model, concatenate .part001 through .part005
in numeric order with no separators. Only the first four parts are 2,000,000,000
bytes each. Compare the complete output to the SHA-256 in manifest.json.
No fine-tuning or requantization is applied. Each pinned upstream repository
includes the Tencent Apache 2.0 license and no separate NOTICE file.

此处仅提供腾讯官方翻译模型，不含应用更新。1.8B 使用完整文件。7B 的五个分片需依次合并并校验整包。
使用 DropSpace 下载时由应用自动处理。两档模型均未微调或重新量化。
