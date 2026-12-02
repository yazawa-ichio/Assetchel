# トラブルシューティング

まず、例外のメッセージと`AssetLoader.Error`の内容を確認してください。ライブラリのログは、シンボルを定義しないと出力されません（[ログ](logging.md)）。

## ビルド

| メッセージ・症状 | 確認する箇所 |
| --- | --- |
| `AssetchelSettings not found` | **Assets/Create/Assetchel/Settings**で設定を作成してください |
| `Unknown set` | 設定の`BuildSets`に、そのビルドセットがあるか |
| `No assets in the set` | 規則の`BuildSets`、`Patterns`、`IgnoreExtensions`。アセットに近いフォルダーの規則だけが適用されます |
| `Two rules for the same folder` | 同じフォルダーに、設定の規則と規則アセットの両方を置いていないか |
| `Invalid pattern in the rule` | 示された行の正規表現 |
| `Bundle name conflict` | 英数字以外の部分だけが異なるフォルダー名・ファイル名。どちらかの名前を変更してください。`the rules for ... both put assets in`の場合は、異なる規則のアセットが同じバンドルになっています（`Grouping`が`Asset`の規則のファイルと、同じ名前のフォルダーに置いた別の規則など）。まとめ方か配置を変更してください |
| `Duplicate key` | 同じパッケージの中に、同じキーとバリアントの組み合わせになるエントリ（または生データ）が2つあります。キーの付け方か、バリアントの値を確認してください。メッセージの`set`は、重複が見つかったビルドセットです |
| `Key conflicts with another package`（ビルド時） | 別のパッケージのエントリまたは生データと、同じキーになっています。バリアントが異なっていても、実行時にパッケージを追加できないため失敗します |
| `No common package for` | 自動のバンドルを使うパッケージ同士に依存関係がありません。どちらかのパッケージに規則で配置するか、`DependsOn`を追加してください |
| `Bundle depends on a package it does not depend on` | パッケージの`DependsOn` |
| `Unknown package` / `Depends on an unknown package` | 規則の`Package`と、パッケージの定義の名前 |
| `Crypto type not found` | 設定・パッケージの`Crypto`がアセンブリ修飾名になっているか、その型が`IAssetchelCrypto`を実装しているか |
| `Crypto type has no parameterless constructor` | 暗号化の型に、引数の無いコンストラクタを用意してください。`AesCtrCrypto`を使う場合は、鍵を渡す派生型を作ります（[暗号化](encryption.md)） |
| `Custom key rule type not found` | 規則の`CustomKeyRule`。生データの規則で使えるのは`FileName`か`RelativePath`だけです |
| `Raw data folder not found` | 生データの`Folder`（プロジェクト直下からの相対パス） |
| `Raw data needs a key` | 生データの規則の`Key`を`FileName`か`RelativePath`にしてください |
| `Invalid Resources rule` | Resourcesの規則では、`Grouping`・`BuildSets`・`Package`・`Encryption`を既定のままにし、`Key`を`None`以外にしてください（[Resources](resources.md#規則)） |
| `Not in a Resources folder` / `Nested Resources folders are not supported` | Resourcesの規則が当たるアセットは、入れ子になっていない`Resources`フォルダーの中に置いてください |
| `Resources path conflict` | ほかの`Resources`フォルダーに、Resourcesからのパスと型が同じアセットがあります。どちらかの名前か場所を変えてください |
| `Assetchel: cannot make the Resources list`（Playerのビルド） | 示された規則の誤り。Resourcesの規則の検査と同じです |
| `is in a Resources folder` / `is used by the Resources asset` の警告が出る | 同じアセットがPlayerとバンドルの両方に入ります。規則か、アセットの置き場所を見直してください（[Resources](resources.md#playerとバンドルの両方に入るもの)） |
| `Assets/AssetchelGenerated`が残っている | Playerのビルドが途中で止まりました。次のビルドの前か、Editorの起動時に消えます |
| 出力先に置けずに失敗する | ほかのプロセス（エクスプローラー、ローカルのサーバーなど）が、書き換える`.version`などのファイルを開いていないか。約3秒待ってもファイルが閉じられなければ失敗します。Editorが開いたバンドルは、ビルドが閉じます。失敗しても、出力先は変わりません |
| `retrying in ... ms` の警告が出る | ほかのプロセスがファイルを一時的に開いていたため、待ってやり直しています。最後に成功していれば、出力に問題はありません |
| `cannot delete` の警告が出る | 古い世代のファイルか、作業用のフォルダーを、ほかのプロセスが開いていたため消せませんでした。出力には影響しません。古い世代のファイルは記録から外れるため、自動では消えません。必要に応じて手で消してください |
| `Invalid line in ...assetchel_builds.txt` | 世代の記録を手で書き換えていないか（[世代の記録](catalog-format.md#世代の記録)） |
| `Cannot remove the only build` | 残っている世代が1つだけの場合は消せません |
| `some catalogs of the kept builds cannot be read` | 残す世代の目録が無いか、読めません（以前の形式の目録など）。何を残すかが分からないため、ファイルは消しません |
| 同梱したアプリの容量が大きい | 出力先をそのままコピーしていないか。前の世代のファイルも入ります。`ExportCurrent`で今の世代だけを書き出してください |
| 何も変更していないのに、`ChangedFiles`にすべてのバンドルが入る | 暗号化の型が、同じ平文から同じ暗号文を作っているか |

## 初期化とパッケージの追加

| メッセージ・症状 | 確認する箇所 |
| --- | --- |
| `Catalog not found` | ビルドしたか。`BuiltinRoot`に`<パッケージ>.version`と目録があるか。ダウンロードする場合は`RemoteBaseUrl`。EditorでAssetDatabaseから読み込む場合も、目録は必要です |
| `Assetchel is already initialized` | 先に`Shutdown`を呼び出してください |
| `Unsupported catalog format` | 現在のライブラリでビルドし直してください |
| `Cannot download the catalog` | 取得元のURL（末尾に`/`を付けない）、配信サーバーの中身、`Error`の`ResponseCode` |
| `Dependency package is not added` | 依存するパッケージを先に追加してください |
| `Dependency package version mismatch` | 依存するパッケージと依存先のパッケージが、別の版からビルドされています。手元の目録が古い場合は、取得元から目録をダウンロードし直して追加します。`RemoteBaseUrl`が無い場合は、同梱した目録の版をそろえてください |
| `Key conflicts with another package` / `Bundle name conflicts with another package` | 別々にビルドしたパッケージを混ぜていないか。全パッケージは1回でビルドします |
| `Key conflicts with a Resources key` | 目録に、Resourcesから読むキーと同じキーがあります。今の規則でビルドし直したか。Editorでは規則からResourcesのキーを求めるため、規則を変えた後はビルドし直してください |
| `Assetchel Resources are not initialized` | `InitializeResources`か`InitializeAsync`を先に呼び出してください |

## 読み込み

| メッセージ・症状 | 確認する箇所 |
| --- | --- |
| プロジェクトにあるのに`AssetKeyNotFoundException`になる | ビルドし直したか（キーは目録から検索します）。規則の`Key`が`None`になっていないか。そのビルドセットに含まれているか。パッケージを追加したか。バリアントの指定が一致せず、バリアントの指定が無いエントリも無いのではないか |
| `ValueTask`を待機すると`InvalidOperationException`になる | 同じ`ValueTask`を2回待機していないか。2回待機する場合は`AsTask()`を使います |
| `OperationCanceledException` | 所有者が読み込みの途中で破棄された、`Cancellation`を取り消した、`Shutdown`した |
| `Asset is not in the bundle` / `Not in the project` | `LoadAsync<T>`の型と、アセットの型 |
| 所有者の引数で`ArgumentException` / `ObjectDisposedException`になる | 破棄済みのGameObject・Component、`Dispose`済みの`AssetScope`を渡していないか |
| `AssetNotDownloadedException` | `DownloadOnLoad`がOFFか`Deny`になっている、またはパッケージに取得元が無い |
| `No crypto for encrypted files` | `AssetchelSetup.Crypto`か`AssetPackageSource.Crypto` |
| `Cannot open the bundle (file not found ...)` | 同梱フォルダーにファイルがあるか。Androidで同梱フォルダーがURLの場合は、`assetchel_files.txt`も配置したか |
| 使っている途中でアセットが消える | 渡したアセットの所有者が、先に解放していないか（`UnloadObjects`が`Destroy`の場合）。必要であれば`Keep`を使います |
| 解放したのにバンドルが閉じない | `UnloadDelaySeconds`の猶予時間。すぐに閉じる場合は`UnloadUnused()`を呼びます。`DescribeLeases()`で、残っている所有者を確認できます |
| 終了時に`unreleased loads remained`が出力される | 解放されていない読み込みの一覧です。`AssetScope`の`Dispose`漏れなどを確認してください |
| Editorで`LeaseCount`が増えない | AssetDatabaseから読み込んだものは、参照カウントの対象になりません |
| Playモードで修正したアセットが反映されない | **Preferences > Assetchel**の**Play Mode Uses AssetDatabase**がOFFになっていないか、パッケージが`ReadsBuiltInEditor`になっていないか。その場合はビルドし直してください |
| `Scenes can be loaded only in Play mode` / `Not a scene` | Playモード中か、キーがシーンのものか |
| `AssetchelResourceMissingException` | Resourcesの一覧にあるキーを読み込めませんでした。`LoadAsync<T>`の型と、アセットの型。Playerであれば、ビルドの後にアセットを移動・削除していないか |
| `Not a Resources key` | `LoadResource`にバンドルのキーを渡しています。`LoadAsync`を使ってください |
| Resourcesのキーだけを初期化した状態で`AssetKeyNotFoundException`になる | バンドルのキーは、`InitializeAsync`の後でなければ読めません |

## ダウンロード

| メッセージ・症状 | 確認する箇所 |
| --- | --- |
| ダウンロードが終わらない | `RetryHandler`に渡された問い合わせに、`Retry()` / `Abort()`で応答したか。`ErrorHandler`が返す`ValueTask`が完了するか。端末がネットワークに接続されていない場合は、接続されるまで待ちます |
| 4xxですぐに失敗する | 408と429を除く4xxは再試行しません。URLと配信サーバーの中身を確認してください |
| `No remote URL or cache root is set` | `RemoteBaseUrl`と`CacheRoot` |
| `size differs from the catalog` | 配信サーバーのファイルが、目録とは異なるバージョンのものになっていないか |
| `The predownload is already running` | 同じ`PredownloadContext`の`RunAsync`を、重ねて呼び出していないか |
| `Assetchel was shut down or reinitialized after this predownload was created` | `CreatePredownload`で作成し直してください |
| `Packages were updated or removed after this predownload was created` | 更新の適用かパッケージの削除の後です。`CreatePredownload`で作成し直してください |

## パッケージと更新

| メッセージ・症状 | 確認する箇所 |
| --- | --- |
| `Files are still in use` | そのパッケージ（更新で内容が変わるバンドル）から読み込んだものを解放したか。一括ダウンロードや、生データのダウンロードが実行中でないか |
| `Cannot remove a package that other packages depend on` | このパッケージに依存しているパッケージを、先に削除してください |
| `No staged update` | 先に`CheckUpdateAsync`を呼び出してください |
| `uses a changed bundle of ... Update ... together` | そのパッケージも`CheckUpdateAsync`で確認し、`ApplyUpdate`に一緒に渡してください |
| `No remote URL is set for the package` | `CheckUpdateAsync`には取得元が必要です |
| `CleanCache`で、ダウンロード済みのDLCのファイルが削除された | 追加していないパッケージのファイルは削除されます。パッケージを追加してから呼び出してください |

## Editor

| メッセージ・症状 | 確認する箇所 |
| --- | --- |
| `AssetchelEditor.Load cannot be used in Play mode` | Playモード中は`AssetLoader.LoadAsync`を使ってください |
| `AssetchelEditor.Load`で、ビルドしたバンドルが読み込めない | `AssetchelEditor.Initialize`で読み込み元を渡したか。手元に目録とファイルがあるか |
| インスペクターに`Assetchel index error`が表示される | 続くメッセージ（`Duplicate key`など）の規則の誤りを直してください。直すまで、ドラッグしても参照は変わりません |
| インスペクターに`Not a public entry`が表示される | キーを付ける規則が、そのアセットに適用されていません |
| インスペクターに`The key changed`が表示される | **Fix**を押すと、GUIDからキーを設定し直します |
| Layoutウィンドウでパッケージが`?`になる | 一覧の上に表示された理由（自動のバンドルのパッケージを決められないなど）。ビルドした結果は`layout.txt`で確認できます |
