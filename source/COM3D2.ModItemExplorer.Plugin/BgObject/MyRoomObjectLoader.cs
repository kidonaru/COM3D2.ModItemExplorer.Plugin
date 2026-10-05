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
    /// ゲーム本体のマイルーム画面に未所持の背景が出てしまう。
    /// カテゴリ表 (GetCategoryName 等が作る) だけは共有するが、画面による違いが無いので無害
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
            _dataMap = null;
            EnsureDataMap();

            try
            {
                _snapshot = CreateInfoList(_dataMap.Values);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("マイルームオブジェクト一覧の作成に失敗しました。");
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
            EnsureDataMap();

            MyRoomCustom.PlacementData.Data data;
            return _dataMap.TryGetValue(myRoomId, out data) ? data : null;
        }

        /// <summary>未読込なら配置物データを読む。失敗しても空の表を入れ、以後 null にはしない</summary>
        private static void EnsureDataMap()
        {
            if (_dataMap != null)
            {
                return;
            }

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
                    try
                    {
                        // nei に行が無い ID は drawName が null・categoryID が 0 のまま返ってくる。
                        // categoryID 0 は GetCategoryName で Assert に落ちるため、ここで捨てる
                        var data = new MyRoomCustom.PlacementData.Data(id, csvParser);
                        if (!string.IsNullOrEmpty(data.drawName))
                        {
                            result[id] = data;
                        }
                    }
                    catch (Exception e)
                    {
                        // カテゴリ表に無いカテゴリ名の行はゲーム側の Assert で例外になる。その 1 件だけ飛ばす
                        MTEUtils.LogWarning("マイルームオブジェクトの読み込みに失敗しました。id={0}", id);
                        MTEUtils.LogException(e);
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
