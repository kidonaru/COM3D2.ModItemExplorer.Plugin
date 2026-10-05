# マイルームカスタムの配置オブジェクトを一覧に出す Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.
> (このリポジトリのワークフロー規約により subagent-driven-development は使わない)

**Goal:** マイルームカスタムで配置できるオブジェクト（背景カテゴリを除く）を、`公式/マイルームオブジェクト/<カテゴリ>/` に一覧表示し、ダブルクリック等の既存操作でモデルとして配置できるようにする。

**Architecture:** 配置経路 `SelfModelPlacer.CreateMyRoomObject`（ファイル名 `MYR_<id>`）とプリセット・SceneEditor 連携は既にあるため、足りない「一覧への登録」だけを公式背景オブジェクト（`OfficialBgObjectLoader` → `LoadOfficialBgObjectItems`）と同じ形で足す。データはゲームの `MyRoomCustom.PlacementData` の static キャッシュには触れず、同じ手順で nei を自前にメインスレッドで読み、ワーカーは控えだけを読む。ツリー項目は既存の `BgObjectItem` を流用し、`BgObjectInfo` に `myRoomId` とサムネイル名を足して見分ける。

**Tech Stack:** C# (.NET Framework 4.7.1) / Unity / UnityInjector プラグイン / MSBuild。実機検証は MCP `com3d25-devbridge`。

**Spec:** なし（本計画の「調査結果」節が仕様の代わり）

## 調査結果（前提）

- `MyRoomCustom.PlacementData.GetAllDatas(true)` で全件取れる（調査で使っただけ。実装では呼ばない。下記参照）。`Data` は `ID` / `drawName` / `categoryID` / `resourceName` / `assetName` / `thumbnailName` / `resourceNightName` を持つ。カテゴリ名は `PlacementData.GetCategoryName(categoryID)`。API は COM3D2 (2.0) も同一（ilspycmd で確認済み）
- 実機 (2.5): 697 件。うち背景 (`categoryID` 1100、カテゴリ名「背景」) 168 件。**背景は今回含めない**（ユーザー決定）。背景以外 529 件は prefab が全件見つかる。フォトモード背景オブジェクトとのアセット重複は 0 件
- サムネイル `thumbnailName + ".tex"` は 697 件中 12 件が実在しない
- `PlacementData.GetData(id)` は存在しない ID で `NDebug.Assert` に落ちる
- **`PlacementData` の static キャッシュ（`GetAllDatas` / `GetData` / `Contains` / `Count` が作る）には触らない。** `CreateData` は未所持の背景を外す処理を `GameObject.Find("CreativeRoomManager")` がある時だけ行い、`Clear()` はマイルーム画面の終了時にしか呼ばれない。エディット画面で先にキャッシュを作ると、その後に入ったゲーム本体のマイルーム画面で未所持の背景まで一覧に出てしまう（計画レビューで指摘）
- そのため一覧はゲームの `CreateData` と同じ手順で自前に読む: `wf.CsvCommonIdManager.ReadEnabledIdList(FileSystemType.Normal, true, "my_room_placement_obj_enabled_list", ref ids)` と `my_room_placement_obj_list.nei` を `CsvParser` で開き、`new PlacementData.Data(id, csv)` を作る。どちらも 2.0 / 2.5 で public（ilspycmd で確認済み）。前例は `HandItem/HandItemNeiLoader.cs`
- `Data` のコンストラクタは `GetCategoryID` 経由でカテゴリ表のキャッシュ（`categoryIdManager`）だけを作る。こちらは画面による違いが無いので触ってよい。nei に行が無い ID は `drawName` が null・`categoryID` が 0 のまま残り、`GetCategoryName(0)` は Assert するため、`drawName` が空のものは捨てる
- 一覧の読み込みはメインスレッドで行う（公式背景オブジェクトと同じく、ワーカーは控えだけを読む）

## Global Constraints

- **コードのコメントとログメッセージは日本語**で書く
- **`deploy.bat` / `deploy.ps1` は絶対に実行しない**
- **git worktree を使わない**
- ビルド確認は **MSBuild を直接叩く**（`debug.bat` はゲームフォルダへ DLL をコピーするため使わない）。Git Bash では `-p:` を使う
  ```bash
  cd source/COM3D2.ModItemExplorer.Plugin
  "C:/Program Files/Microsoft Visual Studio/2022/Community/MSBuild/Current/Bin/MSBuild.exe" \
      COM3D2.ModItemExplorer.Plugin.csproj -p:Configuration=Debug -p:GameVersion=COM3D25 -v:minimal -nologo
  ```
  COM3D2 版は `-p:GameVersion=COM3D2` で同じコマンド。**両版とも警告なしで通ること**
- 自動テストは無い。各タスクの検証は両版ビルド、動作確認は最終タスクで実機に対して行う
- エラー時は例外を投げず `MTEUtils.LogWarning` / `MTEUtils.LogException` を出して 1 件だけスキップする
- ファイル名接頭辞 `MYR_` は `SelfModelPlacer.MyRoomFileNamePrefix` の 1 か所だけに置く（重複定義しない）
- **`MyRoomCustom.PlacementData` の `GetAllDatas` / `GetDatas` / `GetData` / `Contains` / `Count` / `CreateData` をプラグインから呼ばない**（ゲーム本体のキャッシュを汚すため。データは `MyRoomObjectLoader` 経由で引く）。`GetCategoryName` と `Data` のインスタンスメソッド（`GetPrefab`）は使ってよい
- 表示名は `drawName`（日本語）のまま。ゲームの `drawNameTerm` によるローカライズは他の公式アイテムと同じくスコープ外

## Review Focus

1. **サムネイルが無い 12 件**: 共通の背景オブジェクトアイコンで表示され、毎フレームの読み込み要求やログが出続けない → Task 1 のローダーで実在確認して空にし、Task 2 の `thum` が空ならアイコンを返す。Task 4 で実機確認
2. **配置中一覧の表示**: 一覧から置いたものも、プリセット読込・Undo/Redo・SceneEditor から置かれたもの（同じ `MYR_<id>`）も、日本語名とサムネイルで「配置中」に出る → Task 2 の `GetBgObjectInfo` 分岐。Task 4 で確認
3. **存在しない ID の復元**（他環境のプリセット、未所持 DLC）: Assert ダイアログを出さず警告 1 行で null → Task 3。Task 4 で `CreateMyRoomObject(999999, …)` を直接呼んで確認
4. **背景カテゴリが出ない**: 「背景」フォルダがツリーに無い → Task 1。Task 4 で確認
5. **ゲーム本体のマイルーム画面への副作用**: プラグインで一覧を出した後にゲームのマイルームカスタムへ入っても、背景カテゴリの件数（未所持を除いた数）がプラグイン無しと同じ → Task 1 で `PlacementData` のキャッシュに触れない。Task 4 で確認
6. **配置物の当たり判定・影・パーティクル**: 置いたオブジェクトのコライダーがクリックやギズモ操作を邪魔せず、影・パーティクルの見た目が公式背景オブジェクトと同じ整え方になる → Task 3。Task 4 で確認
7. **ロード完了前に置かれた `MYR_`**（起動直後のプリセット・SceneEditor のタイムライン読込）: ロード完了後の `UpdateModelItems` で名前とサムネイルが付く → 既存の再構築に任せる。Task 4 で確認

---

## File Structure

| ファイル | 役割 |
|---|---|
| `source/.../BgObject/MyRoomObjectLoader.cs` (新規) | ゲームのキャッシュに触れずに配置物一覧を読み、ID → `Data` の表と、背景カテゴリを除いた `BgObjectInfo` の控えを作る |
| `source/.../BgObject/BgObjectInfo.cs` (変更) | `myRoomId` / `thumbnailFileName` を追加 |
| `source/.../BgObject/BgObjectItem.cs` (変更) | サムネイルがあればそれを表示 |
| `source/.../Manager/ModItemManager.cs` (変更) | ロード、ツリー登録、配置分岐、配置中の名前・サムネイル解決 |
| `source/.../ModelPlacement/SelfModelPlacer.cs` (変更) | `GetMyRoomFileName` 追加、`CreateMyRoomObject` の堅牢化と prefab の整え処理の共通化 |
| `README.md` (変更) | 機能一覧に追記（変更履歴は release-prep の担当なので触らない） |

（`source/...` は `source/COM3D2.ModItemExplorer.Plugin` の略）

---

## Task 1: データとローダー

**Files:**
- Create: `source/COM3D2.ModItemExplorer.Plugin/BgObject/MyRoomObjectLoader.cs`
- Modify: `source/COM3D2.ModItemExplorer.Plugin/BgObject/BgObjectInfo.cs`
- Modify: `source/COM3D2.ModItemExplorer.Plugin/ModelPlacement/SelfModelPlacer.cs`（`MyRoomFileNamePrefix` 付近 :1870）

**Interfaces:**
- Produces:
  - `BgObjectInfo.myRoomId : int`（0 はマイルーム以外）
  - `BgObjectInfo.thumbnailFileName : string`（拡張子付き。無ければ null）
  - `SelfModelPlacer.GetMyRoomFileName(int myRoomId) : string`（`internal static`、`"MYR_" + id`）
  - `MyRoomObjectLoader.PrepareOnMainThread() : void` / `MyRoomObjectLoader.LoadAll() : List<BgObjectInfo>`
  - `MyRoomObjectLoader.GetData(int myRoomId) : MyRoomCustom.PlacementData.Data`（メインスレッド専用。未読込なら読む。無ければ null。背景カテゴリも返す）

- [ ] **Step 1: `BgObjectInfo` に 2 フィールド追加**

`officialAssetName` の下に追加する。クラス summary の「photo_bg_object_list.nei の 1 行分」は、マイルームも載るので「背景オブジェクト 1 件分（Mod の nei、公式フォトモード、マイルームカスタム）」に直す。

```csharp
        /// <summary>
        /// マイルームカスタムの配置物 ID。マイルーム以外は 0。
        /// マイルームでは officialAssetName に配置ファイル名 (MYR_&lt;id&gt;) を入れる
        /// </summary>
        public int myRoomId;

        /// <summary>ツリーに出すサムネイルのファイル名 (拡張子付き)。無ければ共通アイコンを出す</summary>
        public string thumbnailFileName;
```

- [ ] **Step 2: `SelfModelPlacer.GetMyRoomFileName` を追加**

`ExtractMyRoomId`（:1905）の直前に置く。`CreateMyRoomObject` 内の `"MYR_" + myRoomId` もこれに置き換える。

```csharp
        /// <summary>マイルームオブジェクトの配置ファイル名 ("MYR_&lt;id&gt;")</summary>
        internal static string GetMyRoomFileName(int myRoomId)
        {
            return MyRoomFileNamePrefix + myRoomId;
        }
```

- [ ] **Step 3: `MyRoomObjectLoader` を作る**

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using COM3D2.MotionTimelineEditor;
using wf;

namespace COM3D2.ModItemExplorer.Plugin
{
    /// <summary>
    /// マイルームカスタムの配置物を列挙する。
    /// ゲームの PlacementData.GetAllDatas 等は使わず、同じ手順で自前に読む。
    /// あちらの static キャッシュはマイルーム画面の中で作られる前提 (未所持の背景を外す処理が
    /// CreativeRoomManager の有無で変わり、Clear は画面終了時だけ) のため、外で先に作ると
    /// ゲーム本体のマイルーム画面に未所持の背景が出てしまう
    /// </summary>
    public static class MyRoomObjectLoader
    {
        private const string NeiFileName = "my_room_placement_obj_list.nei";
        private const string EnabledListName = "my_room_placement_obj_enabled_list";

        /// <summary>背景まるごとの配置物。重く昼夜で prefab が変わるうえ未所持の判定も要るため一覧に出さない</summary>
        private const string BgCategoryName = "背景";

        /// <summary>サムネイルの拡張子</summary>
        private const string ThumbnailExtension = ".tex";

        /// <summary>ID -> 配置物データ。メインスレッド専用。null は未読込</summary>
        private static Dictionary<int, MyRoomCustom.PlacementData.Data> _dataMap;

        /// <summary>PrepareOnMainThread で作った一覧。ワーカーはこちらだけを読む</summary>
        private static List<BgObjectInfo> _snapshot = new List<BgObjectInfo>();

        /// <summary>
        /// 配置物一覧を読み直し、ワーカー用の控えを作る。メインスレッドから呼ぶこと
        /// </summary>
        public static void PrepareOnMainThread()
        {
            try
            {
                _dataMap = ReadDataMap();
                _snapshot = CreateInfoList(_dataMap.Values);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("マイルームオブジェクト一覧の読み込みに失敗しました。");
                MTEUtils.LogException(e);
            }
        }

        /// <summary>PrepareOnMainThread で作った一覧を返す。ワーカーから呼んでよい</summary>
        public static List<BgObjectInfo> LoadAll()
        {
            return _snapshot;
        }

        /// <summary>
        /// 配置物データを返す。無ければ null。メインスレッドから呼ぶこと。
        /// ツリーのロード前にプリセットや SceneEditor から配置されることがあるため、未読込ならここで読む。
        /// 一覧に出さない背景カテゴリも返す (SceneEditor 側で置かれた分の復元に要る)
        /// </summary>
        public static MyRoomCustom.PlacementData.Data GetData(int myRoomId)
        {
            if (_dataMap == null)
            {
                try
                {
                    _dataMap = ReadDataMap();
                }
                catch (Exception e)
                {
                    MTEUtils.LogWarning("マイルームオブジェクト一覧の読み込みに失敗しました。");
                    MTEUtils.LogException(e);
                    // 失敗した 1 回で諦め、配置のたびに読み直してログを重ねないようにする
                    _dataMap = new Dictionary<int, MyRoomCustom.PlacementData.Data>();
                }
            }

            MyRoomCustom.PlacementData.Data data;
            return _dataMap.TryGetValue(myRoomId, out data) ? data : null;
        }

        /// <summary>PlacementData.CreateData と同じ手順で、有効 ID の配置物データを読む</summary>
        private static Dictionary<int, MyRoomCustom.PlacementData.Data> ReadDataMap()
        {
            var result = new Dictionary<int, MyRoomCustom.PlacementData.Data>();

            var enabledIds = new HashSet<int>();
            CsvCommonIdManager.ReadEnabledIdList(
                CsvCommonIdManager.FileSystemType.Normal, true, EnabledListName, ref enabledIds);

            using (var file = GameUty.FileSystem.FileOpen(NeiFileName))
            using (var csvParser = new CsvParser())
            {
                if (file == null || !csvParser.Open(file))
                {
                    MTEUtils.LogWarning("マイルームオブジェクト一覧を開けませんでした。{0}", NeiFileName);
                    return result;
                }

                foreach (var id in enabledIds.OrderBy(id => id))
                {
                    // nei に行が無い ID は drawName が null・categoryID が 0 のまま返ってくる。
                    // categoryID 0 は GetCategoryName で Assert に落ちるため、ここで捨てる
                    var data = new MyRoomCustom.PlacementData.Data(id, csvParser);
                    if (!string.IsNullOrEmpty(data.drawName))
                    {
                        result[id] = data;
                    }
                }
            }

            return result;
        }

        private static List<BgObjectInfo> CreateInfoList(IEnumerable<MyRoomCustom.PlacementData.Data> dataList)
        {
            var result = new List<BgObjectInfo>(512);

            foreach (var data in dataList)
            {
                var category = MyRoomCustom.PlacementData.GetCategoryName(data.categoryID);
                if (category == BgCategoryName)
                {
                    continue;
                }

                result.Add(new BgObjectInfo
                {
                    category = category,
                    name = data.drawName,
                    isOfficial = true,
                    officialAssetName = SelfModelPlacer.GetMyRoomFileName(data.ID),
                    myRoomId = data.ID,
                    thumbnailFileName = GetThumbnailFileName(data.thumbnailName),
                });
            }

            return result;
        }

        /// <summary>実在するサムネイルのファイル名を返す。無ければ null (読み込み要求を出し続けないため)</summary>
        private static string GetThumbnailFileName(string thumbnailName)
        {
            if (string.IsNullOrEmpty(thumbnailName))
            {
                return null;
            }

            var fileName = thumbnailName + ThumbnailExtension;
            return GameUty.FileSystem.IsExistentFile(fileName) ? fileName : null;
        }
    }
}
```

`GetCategoryName` は未知のカテゴリ ID で Assert するが、`categoryID` は `Data` のコンストラクタが同じカテゴリ表から引いた値で、行の無い ID（0）は `ReadDataMap` で捨てているので未知にはならない。1 件ごとの try/catch は付けず、全体の try/catch で受ける（1 件でも壊れていればゲーム側のマイルーム画面も同様に壊れる）。
`ReadDataMap` の `CsvCommonIdManager` / `CsvParser` は `HandItem/HandItemNeiLoader.cs` と同じ using（`wf`）で解決できる。

- [ ] **Step 4: 両版ビルド**

Global Constraints のコマンドを COM3D25 / COM3D2 の両方で実行。Expected: 警告 0・エラー 0（`SelfModelPlacer.MyRoomFileNamePrefix` が `private const` のままで `GetMyRoomFileName` から参照できることを含む）。

- [ ] **Step 5: コミット**

```bash
git add source/COM3D2.ModItemExplorer.Plugin/BgObject/MyRoomObjectLoader.cs source/COM3D2.ModItemExplorer.Plugin/BgObject/BgObjectInfo.cs source/COM3D2.ModItemExplorer.Plugin/ModelPlacement/SelfModelPlacer.cs
git commit -m "feat(model): マイルームの配置物を読むローダーを足す"
```

---

## Task 2: ツリー登録・配置・配置中の表示

**Files:**
- Modify: `source/COM3D2.ModItemExplorer.Plugin/Manager/ModItemManager.cs`
- Modify: `source/COM3D2.ModItemExplorer.Plugin/BgObject/BgObjectItem.cs`

**Interfaces:**
- Consumes: Task 1 の `MyRoomObjectLoader.PrepareOnMainThread/LoadAll`、`BgObjectInfo.myRoomId/thumbnailFileName`、`SelfModelPlacer.ExtractMyRoomId(string)`（既存 internal static）。`ModelPlacerManager.selfPlacer` は private なので、中継の `ModelPlacerManager.CreateMyRoomObject(int, int, bool)` を Step 4 で足す
- Produces: `ModItemManager.OfficialMyRoomObjectDirName = "マイルームオブジェクト"`

- [ ] **Step 1: フィールドと LoadState を追加**

`_officialBgObjectInfoMap`（:229）の下に:

```csharp
        /// <summary>マイルームオブジェクトの配置名 (MYR_&lt;id&gt;) -> 情報。配置中アイテムの表示名解決に使う</summary>
        private Dictionary<string, BgObjectInfo> _myRoomObjectInfoMap = new Dictionary<string, BgObjectInfo>(512, StringComparer.Ordinal);
```

`OfficialHandItemDirName`（:236）の下に:

```csharp
        /// <summary>マイルームカスタムの配置物を置く Official 直下のフォルダ名</summary>
        public static readonly string OfficialMyRoomObjectDirName = "マイルームオブジェクト";
```

`LoadState` に `LoadOfficialMyRoomObjectItems` を `LoadOfficialBgObjectItems` の直後へ追加。

- [ ] **Step 2: メインスレッド準備とワーカーの呼び出し順**

:321 の `OfficialBgObjectLoader.PrepareOnMainThread();` の直後に `MyRoomObjectLoader.PrepareOnMainThread();` を追加。
ワーカー（:354）の `LoadOfficialBgObjectItems();` の直後に `LoadOfficialMyRoomObjectItems();` を追加。

- [ ] **Step 3: `LoadOfficialMyRoomObjectItems` を追加**

`LoadOfficialBgObjectItems` の直後に置く。

```csharp
        private void LoadOfficialMyRoomObjectItems()
        {
            MTEUtils.LogDebug("[ModMenuItemManager] LoadOfficialMyRoomObjectItems");
            loadState = LoadState.LoadOfficialMyRoomObjectItems;

            var infoList = MyRoomObjectLoader.LoadAll();

            // 配置中一覧の描画 (メインスレッド) が毎フレーム引くため、組み上げてから参照ごと差し替える
            var infoMap = new Dictionary<string, BgObjectInfo>(infoList.Count, StringComparer.Ordinal);
            var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var info in infoList)
            {
                try
                {
                    infoMap[info.officialAssetName] = info;

                    var itemPath = MTEUtils.CombinePaths(
                        OfficialDirName, OfficialMyRoomObjectDirName, info.category, info.name);
                    if (!usedPaths.Add(itemPath))
                    {
                        // 同じカテゴリに同名の配置物があるため ID で見分ける
                        itemPath = MTEUtils.CombinePaths(
                            OfficialDirName, OfficialMyRoomObjectDirName, info.category,
                            info.name + "_" + info.myRoomId);
                        usedPaths.Add(itemPath);
                    }

                    GetOrCreateBgObjectItem(itemPath, info);
                }
                catch (Exception e)
                {
                    MTEUtils.LogException(e);
                }
            }

            _myRoomObjectInfoMap = infoMap;
        }
```

`isOfficial = true` なので `RemoveStaleBgObjectItems` の掃除対象からは外れ、`fullPath` が null なので `ValidateItemFile` でも消えない（公式背景オブジェクトと同じ扱い）。

- [ ] **Step 4: 配置の分岐**

`CreateBgObjectModel`（:1026）の `if (item.info.isOfficial)` の前に分岐を足す（`officialAssetName` が `MYR_<id>` なので順序が重要）:

```csharp
                if (item.info.myRoomId != 0)
                {
                    modelPlacerManager.CreateMyRoomObject(item.info.myRoomId, 0, true);
                }
                else if (item.info.isOfficial)
```

`ModelPlacerManager`（`ModelPlacement/ModelPlacerManager.cs:83` の `CreateOfficialBgObject` の下）に中継を追加:

```csharp
        public void CreateMyRoomObject(int myRoomId, int group, bool visible)
        {
            selfPlacer.CreateMyRoomObject(myRoomId, group, visible);
        }
```

- [ ] **Step 5: 配置中の名前解決**

`GetBgObjectInfo`（:2038）に MyRoom の分岐を足す。プリセット・SceneEditor から置かれた分も同じファイル名なのでここで一緒に解決される。

```csharp
            if (SelfModelPlacer.ResolvePlacementType(fileName) == ModelPlacementType.MyRoom)
            {
                return _myRoomObjectInfoMap.GetOrDefault(fileName);
            }
```

（`Prefab` 分岐の前に置く。`MYR_123` は拡張子を持たないが `ResolvePlacementType` が先に MyRoom を返すため、Prefab 分岐と競合はしない。読みやすさのため MyRoom を先に書く）

背景カテゴリの `MYR_<id>`（SceneEditor 側で置かれたもの）は辞書に無いので null になる。`UpdateModelItem`（:2649-2678）は背景オブジェクトでも menu でもないものを `RemoveItem` するため、従来どおり「配置中」一覧には出ない（今回の変更による回帰ではない。背景を一覧に出さない決定に合わせてそのままにする）。

- [ ] **Step 6: サムネイル**

`BgObjectItem.thum`（`BgObject/BgObjectItem.cs`）の getter を、サムネイル名があれば `TextureManager` から引くように変える。`TextureManager.GetTexture` は非同期読み込みで初回は null を返すため、null の間はアイコンを返しつつ `_thum` に保存しない。

```csharp
            get
            {
                if (_thum != null)
                {
                    return _thum;
                }

                var thumbnailFileName = info?.thumbnailFileName;
                if (!string.IsNullOrEmpty(thumbnailFileName))
                {
                    // 読み込み完了までは null が返るので、その間は共通アイコンで埋めて次のフレームで引き直す。
                    // 読み込みに失敗した場合も TextureManager が null をキャッシュするため、再要求は出ない
                    var texture = textureManager.GetTexture(thumbnailFileName);
                    if (texture == null)
                    {
                        return PluginInfo.BgObjectIconTexture;
                    }
                    _thum = texture;
                    return _thum;
                }

                _thum = PluginInfo.BgObjectIconTexture;
                return _thum;
            }
```

setter の「破棄しない」コメントは、サムネイルも `TextureManager` のキャッシュ所有なので「共有のアイコン・キャッシュ所有のサムネイルなので破棄してはいけない」に直す。
ファイル冒頭の summary（「nei で宣言された背景オブジェクト 1 件」）も、公式・マイルームを含む書き方に直す。
`ModelBgObjectItem` は `BgObjectItem` を継承し `info` を持つので、配置中一覧のアイコンもこれでサムネイルになる。

`GetModelThum`（:2122）の背景オブジェクト分岐も同じくサムネイルを優先する:

```csharp
            if (IsBgObjectModelFileName(fileName))
            {
                var thumbnailFileName = GetBgObjectInfo(fileName)?.thumbnailFileName;
                if (!string.IsNullOrEmpty(thumbnailFileName))
                {
                    var thum = TextureManager.instance.GetTexture(thumbnailFileName);
                    if (thum != null)
                    {
                        return thum;
                    }
                }
                return PluginInfo.BgObjectIconTexture;
            }
```

（実装時に `GetModelThum` 冒頭の `var thum` と名前が衝突するなら `thumbnail` にする）

- [ ] **Step 7: 両版ビルド** — Expected: 警告 0・エラー 0

- [ ] **Step 8: コミット**

```bash
git add source/COM3D2.ModItemExplorer.Plugin/Manager/ModItemManager.cs source/COM3D2.ModItemExplorer.Plugin/BgObject/BgObjectItem.cs source/COM3D2.ModItemExplorer.Plugin/ModelPlacement/ModelPlacerManager.cs
git commit -m "feat(model): マイルームの配置物を公式ツリーに出して配置できるようにする"
```

---

## Task 3: `CreateMyRoomObject` の堅牢化

**Files:**
- Modify: `source/COM3D2.ModItemExplorer.Plugin/ModelPlacement/SelfModelPlacer.cs`（`CreateGameModel` :815-893、`CreateMyRoomObject` :918-948）

**Interfaces:**
- Produces: `private static void PrepareGamePrefabInstance(GameObject modelGo)`

- [ ] **Step 1: 整え処理を共通化**

`CreateGameModel` の「影・当たり判定・パーティクルの既定をスタジオ配置向けに整える」3 つの foreach（`castshadow` の影オフ、Collider 無効化、ParticleSystem のループ化）をそのまま `PrepareGamePrefabInstance(GameObject modelGo)` へ切り出し、`CreateGameModel` からはそれを呼ぶ。summary は「公式 prefab を複製した直後に、影・当たり判定・パーティクルの既定をスタジオ配置向けに整える」。

- [ ] **Step 2: `CreateMyRoomObject` を直す**

```csharp
        public StudioModelStatWrapper CreateMyRoomObject(int myRoomId, int group, bool visible)
        {
            GameObject modelGo = null;
            try
            {
                // ゲームの PlacementData.GetData はキャッシュを汚すうえ未知の ID で Assert に落ちるため、
                // 自前のローダーから引く (他環境のプリセットや未所持パックでは null)
                var data = MyRoomObjectLoader.GetData(myRoomId);
                if (data == null)
                {
                    MTEUtils.LogWarning("マイルームオブジェクトが見つかりません。id={0}", myRoomId);
                    return null;
                }

                var prefab = data.GetPrefab();
                if (prefab == null)
                {
                    MTEUtils.LogWarning("マイルームオブジェクトのプレハブが見つかりません。id={0}", myRoomId);
                    return null;
                }

                modelGo = UnityEngine.Object.Instantiate(prefab);
                SetLayerRecursively(modelGo, GetModelLayer());
                PrepareGamePrefabInstance(modelGo);

                return RegisterCreatedModel(
                    modelGo, GetMyRoomFileName(myRoomId), group, visible, new List<UnityEngine.Object>(),
                    keepPrefabTransform: true);
            }
            catch (Exception e)
            { /* 既存のまま */ }
        }
```

既存の `MyRoomCustom.PlacementData.GetData(myRoomId)` 呼び出しは `MyRoomObjectLoader.GetData` に置き換わり、プラグインからゲームのキャッシュを作る経路が無くなる。
`modelGo.name` は設定しない（`RegisterCreatedModel` がファイル名からモデル名を付けるため）。

`PrepareGamePrefabInstance` を通すことで、従来の `CreateMyRoomObject` に無かった処理が 3 つ加わる。Collider の無効化、名前に `castshadow` を含むレンダラーの影オフ、パーティクルのループ化である。ゲームの `CreateOdoguObject` は prefab をそのまま複製するだけで、クリック選択のため Collider をむしろ足す（`AddEvent_ObjectClickSelect`）。スタジオ配置ではクリックで選ばずギズモで操作するので、公式背景オブジェクトと同じ扱いにそろえる。見た目への影響は Task 4 で確認する。

- [ ] **Step 3: 両版ビルド** — Expected: 警告 0・エラー 0

- [ ] **Step 4: コミット**

```bash
git add source/COM3D2.ModItemExplorer.Plugin/ModelPlacement/SelfModelPlacer.cs
git commit -m "fix(model): マイルームの配置物をゲームのキャッシュに触れず当たり判定なしで置く"
```

---

## Task 4: 実機検証とドキュメント

**Files:**
- Modify: `README.md:127-128`

- [ ] **Step 1: 実機へ反映**

ゲーム起動中は DLL を差し替えられないため、`com3d25-devbridge:restart-verify` スキルの手順でゲームを終了 → `debug.bat com3d25` で DLL を反映 → 起動 → エディット画面へ。

- [ ] **Step 2: 検証（`eval_csharp` / `screenshot` / `tail_log`）**

1. ツリーに `公式/マイルームオブジェクト` があり、家具・壁・机・椅子・小物・照明・敷物・扉・調理器具の 9 カテゴリがある。**「背景」は無い**。合計 529 件前後（ModItemManager の `_myRoomObjectInfoMap.Count` をリフレクションで読む）
2. サムネイルが表示される（スクリーンショット）。サムネイルの無い 12 件は共通アイコン。`tail_log` に同じテクスチャの読み込みログが繰り返し出ていない
3. `Resources` 由来（例: 棚Ａ(小) id=10）と `.asset_bg` 由来（例: カジノ_椅子２ id=3240）、照明（例: 電灯Ａ id=1230）を 1 件ずつ配置し、見た目の向き・大きさ・影が正しい。パーティクルを持つ配置物があれば不自然なループになっていない。「配置中」に日本語名とサムネイルで出る
4. 配置したオブジェクトの Collider がすべて `enabled == false`
5. プリセット保存 → 全削除 → プリセット読込で復元され、名前とサムネイルが付く。Undo/Redo でも同じ。背景カテゴリの `MYR_` が「配置中」に出ないのは従来どおり
6. `eval_csharp` で `ModelPlacerProvider.CreateModel("MyRoom", "MYR_999999", 999999, 0, 0, true)` を呼ぶ。ダイアログが出ず、警告 1 行を出して null が返ること
7. **ゲーム本体への副作用が無い**: ここまでの操作の後、リフレクションで `MyRoomCustom.PlacementData` の private static `enabledIDList` が null のままである（プラグインがキャッシュを作っていない）
8. ゲームを再起動し、プリセットを含むシーンを起動直後に読み込む（ツリーのロード完了前に `MYR_` が復元される状況）。ロード完了後に「配置中」へ名前とサムネイルが付く
9. 既存の公式背景オブジェクト・Mod 背景オブジェクトの配置が今までどおり動く（回帰）

不具合が出たら原因のタスクを直して Step 1 からやり直す。

- [ ] **Step 3: README の機能一覧を更新**

:127-128 を以下にする:

```markdown
- 公式の背景オブジェクト(家具・道具・文房具・グルメ・パーティクル等)、マイルームカスタムの配置オブジェクト、ハンドアイテムの表示
  - `公式`の`背景オブジェクト`/`マイルームオブジェクト`/`ハンドアイテム`フォルダにカテゴリ別で表示します
  - マイルームカスタムの「背景」カテゴリ(背景まるごとの配置物)は表示しません
```

- [ ] **Step 4: コミット**

```bash
git add README.md
git commit -m "docs(readme): マイルームオブジェクトの一覧表示を機能一覧に足す"
```

---

## Self-Review メモ

- 要件「マイルームの配置物を一覧に出す」→ Task 1（データ）+ Task 2（ツリー）。「配置できる」→ Task 2 Step 4 + 既存 `CreateMyRoomObject`。「背景を含めない」→ Task 1 `BgCategoryName`
- Review Focus 1〜7 はそれぞれ Task 4 Step 2 の 2 / 3・5 / 6 / 1 / 7 / 3・4 / 8 で確認する
- 型の一貫性: `MyRoomObjectLoader.GetData(int)`、`GetMyRoomFileName(int)`、`BgObjectInfo.myRoomId`、`thumbnailFileName`、`OfficialMyRoomObjectDirName`、`_myRoomObjectInfoMap` は全タスクで同名

## レビュー却下メモ

- `_itemNameMap` で `drawName` が他アイテムの itemName と衝突する懸念 — 既存の公式背景オブジェクトと同じ構造で、`GetItemByName` の主な利用は menu ファイル名（拡張子付き）の引き当てのため、日本語の配置物名とは実質衝突しない。未確認のまま見送り
- `CreateMyRoomObject` で `modelGo.name` を設定していない — `RegisterCreatedModel` がファイル名からモデル名（`name = modelName`）を付けるため不要。誤検知
