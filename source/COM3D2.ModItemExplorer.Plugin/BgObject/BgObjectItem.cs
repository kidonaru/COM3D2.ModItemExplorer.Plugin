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
            // 既定の setter は旧テクスチャを Destroy するが、ここは全アイテム共有のアイコンか
            // TextureManager のキャッシュが持つサムネイルなので破棄してはいけない
            set => _thum = value;
        }
    }
}
