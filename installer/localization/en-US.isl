; DropSpace installer interface; base wizard translations come from pinned Inno Setup 7.0.2.
[LangOptions]
LanguageName=English

[CustomMessages]
ExplorerContextTask=Add Send to DropSpace to File Explorer
SendToTask=Add DropSpace to the Windows Send To menu
IntegrationGroup=Windows integration:
SendToDropSpace=Send to DropSpace
RegisterIdentity=Registering the signed DropSpace Windows Share identity…
DowngradeBlocked=A newer DropSpace version is already installed. Setup blocked this downgrade to protect the installation. Use a newer installer, or explicitly pass /ALLOWDOWNGRADE=1 if you intentionally need to test a downgrade.
InstallCloseBlocked=DropSpace is still running and could not close gracefully. Choose Exit DropSpace, then run Setup again.
UninstallCloseBlocked=DropSpace is still running and could not close gracefully. Choose Exit DropSpace, then start uninstall again.
DeleteData=Also delete local data and settings
DeleteDataFailed=Complete uninstall could not remove the DropSpace local data directory.
DeleteDataHelp=Original files are kept.
CleanInstallGroup=App data
CleanInstallTask=Clean install (delete all local DropSpace data)
CleanInstallWarning=This permanently deletes settings, clipboard history, stored copies, device pairings, agent permissions, translation keys and downloaded components for the current Windows user. All DropSpace editions share this data. Original files outside the data folder are kept.
CleanInstallFailed=Could not clear all DropSpace data. Close DropSpace, check the data folder and retry.
CleanInstallTitle=Delete all local DropSpace data?
CleanInstallProceed=Delete and install
CleanInstallBlocked=Setup cannot safely clear the DropSpace data folder. Close files in use and choose a separate install folder.
