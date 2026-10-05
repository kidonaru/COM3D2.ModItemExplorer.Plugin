namespace COM3D2.ModItemExplorer.Plugin
{
    /// <summary>
    /// 背景オブジェクト 1 件分 (Mod の photo_bg_object_list.nei の 1 行、公式フォトモード、マイルームカスタム)。
    /// nei の「ＩＤ」列は実データで重複していて識別子に使えないため持たせていない。
    /// 「内部名」(公式の create_prefab_name / Resources の prefab) 列は
    /// 公式アセット専用で mod では常に空なので同じく持たない
    /// </summary>
    public class BgObjectInfo
    {
        /// <summary>nei の「カテゴリー」列。タグ表示に使う (例: "mod")</summary>
        public string category;

        /// <summary>nei の「名前」列。ツリー上の表示名</summary>
        public string name;

        /// <summary>nei の「アセットバンドル」列。拡張子なし。実質の一意キー</summary>
        public string assetBundleName;

        /// <summary>由来した nei のフルパス。ツリー位置と生存確認に使う</summary>
        public string neiFilePath;

        /// <summary>
        /// ゲーム本体の phot_bg_object_list.nei 由来なら true。
        /// 公式は nei ファイルを持たないため neiFilePath は null になる
        /// </summary>
        public bool isOfficial;

        /// <summary>
        /// 公式のみ。配置時に渡すファイル名 (prefab 名、無ければアセットバンドル名)。
        /// SelfModelPlacer.CreateGameModel と配置プリセットの fileName はこの値で一致させる
        /// </summary>
        public string officialAssetName;

        /// <summary>
        /// マイルームカスタムの配置物 ID。マイルーム以外は 0。
        /// マイルームでは officialAssetName に配置ファイル名 (MYR_&lt;id&gt;) を入れる
        /// </summary>
        public int myRoomId;

        /// <summary>ツリーに出すサムネイルのファイル名 (拡張子付き)。無ければ共通アイコンを出す</summary>
        public string thumbnailFileName;
    }
}
