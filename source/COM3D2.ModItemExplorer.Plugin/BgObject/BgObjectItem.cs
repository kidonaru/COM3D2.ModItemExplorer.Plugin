using UnityEngine;

namespace COM3D2.ModItemExplorer.Plugin
{
    /// <summary>
    /// 背景オブジェクト 1 件。Mod の nei で宣言された .asset_bg、公式フォトモードの背景オブジェクト、
    /// マイルームカスタムの配置物のいずれか (BgObjectInfo で見分ける)。
    /// menu を持たないため MenuItem ではなく ModItemBase を直接継承する
    /// </summary>
    public class BgObjectItem : ModItemBase
    {
        public BgObjectInfo info { get; set; }

        public override string tag => info?.category ?? "オブジェクト";

        public override Color tagColor =>
            new Color(0.3f, 0.5f, 0.7f, config.tagBGAlpha);

        public override bool canFavorite => true;

        public override Texture2D thum
        {
            get
            {
                if (_thum != null) return _thum;

                var fileName = (this as IModelItem)?.model?.infoWrapper?.fileName;
                if (fileName == null && info != null)
                {
                    fileName = info.isOfficial ? info.officialAssetName
                        : info.assetBundleName + BgObjectAssetLoader.AssetBgExtension;
                }
                return modItemManager.GetBgObjectThum(fileName, info);
            }
            set => _thum = value;
        }
    }
}
