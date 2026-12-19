# Windows 清洁安装回归

在一次性 Windows x64 测试账户中使用 PowerShell 7。从仓库根目录运行以下命令。三个入口都读取当前检出的 `installer/DropSpace.iss`，不安装 DropSpace，也不清理真实的应用目录。

```powershell
$source = (Resolve-Path ./installer/DropSpace.iss).Path
$compiler = & ./scripts/Install-InnoSetup.ps1 | Select-Object -Last 1
$tests = (Resolve-Path ./tests/DropSpace.Installer).Path
& "$tests/Invoke-CleanInstallFailureRegression.ps1" -InstallerSource $source -CompilerPath $compiler
& "$tests/Invoke-CleanInstallPathRegression.ps1" -InstallerSource $source -InnoCompiler $compiler
& "$tests/Invoke-CleanInstallNativeRegression.ps1" -InstallerSource $source -InnoCompiler $compiler
```

仓库安装脚本校验下载摘要和发布者。测试检查实际编译引擎为 Inno Setup 7.0.2。当前 x64 启动器的文件属性会显示 `0.0.0.0`。每项测试默认使用新的临时目录，也可分别传入尚不存在的 `-OutputDirectory`。报告保留安装器源码摘要，Windows 检出时的换行转换会影响该值。

## 每项测试验证什么

| 入口 | 测试边界 | 结果文件 |
| --- | --- | --- |
| `Invoke-CleanInstallFailureRegression.ps1` | 在生成的测试副本中给生产函数注入内存故障，覆盖目录部分删除、删除前后无法确认根目录、枚举中断、第二个凭据删除失败、凭据缺失、启动项拒绝、重试、静默、更新和降级。真实 Inno 进程分别退出 9 和 0 | `manifest.json`、`failure-results.txt`、`success-results.txt` 和安装日志 |
| `Invoke-CleanInstallPathRegression.ps1` | 12 个原生路径用例。通过句柄解析真实 NTFS 目录及 junction，在数据根和安装路径分别存在或尚未创建时检查边界。进程锁及删除探测使用固定结果 | `path-results.tsv`、`path-run.json` |
| `Invoke-CleanInstallNativeRegression.ps1` | 核对 592 字节的目录枚举记录、8 字节的注册表句柄、非 ASCII 文件名、文件独占锁、外部目录链接、目录访问拒绝、注册表写入拒绝及恢复。仅在新建的临时目录和当前用户下的随机测试子键设置权限 | `native-results.json`、`deny.log`、`allow.log` |

故障套件可另用 `-GenerateOnly` 生成测试副本，生成结果不代表编译或执行通过。旧版复现时，给前两个脚本传入从 `v1.4.0-beta.7` 单独检出的原始安装器，并确认失败报告确实指向相应的行为。旧版没有第三项测试需要的原生目录和注册表函数。

## 实际向导另测

在全新 Windows 虚拟机中用合成文件、翻译连接和启动项，验证清洁安装默认不勾选、取消后数据完好、再次安装不继承选择。通过目录链接选择落入数据根的新安装路径，确认写入前拒绝。锁住文件后重试，检查外部原件、无关凭据和其他启动项仍在。用实际安装向导验证失败时没有启动应用，成功后能重试剩余清理。普通卸载保留数据，明确请求完整卸载时再清理。升级和降级另用实际的上一版安装程序对照。

退出 9 表示程序文件已经安装，但清理没有完成。清洁安装无法还原已经删除的文件。上述静态路径用例不覆盖其他进程在检查和删除之间持续替换目录链接的竞态。
