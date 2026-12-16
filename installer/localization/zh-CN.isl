; DropSpace installer interface; base wizard translations come from pinned Inno Setup 7.0.2.
[LangOptions]
LanguageName=简体中文

[CustomMessages]
ExplorerContextTask=在文件资源管理器中添加“发送到 DropSpace”
SendToTask=将 DropSpace 添加到 Windows“发送到”菜单
IntegrationGroup=Windows 集成：
SendToDropSpace=发送到 DropSpace
RegisterIdentity=正在注册已签名的 DropSpace Windows 共享身份…
DowngradeBlocked=已安装更新版本的 DropSpace。安装程序已阻止降级以保护现有安装。请使用更新的安装程序；如果确实需要测试降级，请明确传入 /ALLOWDOWNGRADE=1。
InstallCloseBlocked=DropSpace 仍在运行，无法正常退出。请先选择“退出 DropSpace”，然后重新运行安装程序。
UninstallCloseBlocked=DropSpace 仍在运行，无法正常退出。请先选择“退出 DropSpace”，然后重新开始卸载。
DeleteData=同时删除本地数据和设置
DeleteDataFailed=完整卸载未能删除 DropSpace 本地数据目录。
DeleteDataHelp=保留原始文件。
CleanInstallGroup=应用数据
CleanInstallTask=清洁安装（清空 DropSpace 本地数据）
CleanInstallWarning=将永久删除当前用户的设置、剪贴板历史、文件副本、设备配对、Agent 授权、翻译密钥和已下载组件。所有版本共用这些数据。数据目录外的原文件会保留。
CleanInstallFailed=未能清空 DropSpace 数据。请退出应用，检查数据目录后重试。
CleanInstallTitle=清空 DropSpace 本地数据？
CleanInstallProceed=清空并安装
CleanInstallBlocked=无法安全清空数据。请关闭占用文件的程序，确保安装目录与数据目录分开。
