; DropSpace installer interface; base wizard translations come from pinned Inno Setup 7.0.2.
[LangOptions]
LanguageName=日本語

[CustomMessages]
ExplorerContextTask=エクスプローラーに「DropSpace に送る」を追加
SendToTask=Windows の「送る」メニューに DropSpace を追加
IntegrationGroup=Windows との連携：
SendToDropSpace=DropSpace に送る
RegisterIdentity=署名済みの DropSpace Windows 共有 ID を登録しています…
DowngradeBlocked=新しいバージョンの DropSpace が既にインストールされています。現在のインストールを保護するため、旧バージョンへの変更を中止しました。新しいインストーラーを使用してください。旧バージョンへの変更を意図的にテストする場合は、/ALLOWDOWNGRADE=1 を明示的に指定してください。
InstallCloseBlocked=DropSpace がまだ実行中で、正常に終了できませんでした。「DropSpace を終了」を選択してから、セットアップをやり直してください。
UninstallCloseBlocked=DropSpace がまだ実行中で、正常に終了できませんでした。「DropSpace を終了」を選択してから、アンインストールをやり直してください。
DeleteData=ローカルデータと設定も削除する
DeleteDataFailed=完全アンインストールで DropSpace のローカルデータフォルダーを削除できませんでした。
DeleteDataHelp=元のファイルは保持されます。
CleanInstallGroup=アプリのデータ
CleanInstallTask=クリーンインストール（DropSpace のローカルデータを削除）
CleanInstallWarning=このユーザーの設定、クリップボード履歴、ファイルのコピー、デバイスのペアリング、エージェントの権限、翻訳キー、ダウンロード済みコンポーネントを完全に削除しますか？すべてのバージョンの DropSpace に影響します。データフォルダー外のファイルは残ります。
CleanInstallFailed=DropSpace のデータをすべて削除できませんでした。アプリを終了し、データフォルダーを確認してから再試行してください。
CleanInstallTitle=DropSpace のローカルデータをすべて削除しますか？
CleanInstallProceed=削除してインストール
CleanInstallBlocked=データを安全に削除できません。使用中のファイルを閉じ、データの保存先とは別のインストール先を選んでください。
