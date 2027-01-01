using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml.Serialization;
using COM3D2.MotionTimelineEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace COM3D2.ModItemExplorer.Plugin
{
    /// <summary>
    /// MotionTimelineEditor に頼らず、プラグイン単体で .menu アイテムをシーンに配置する。
    /// モデルはラッパー GameObject でくるんでギズモを付け、共通の配置親の下にぶら下げる。
    /// </summary>
    public class SelfModelPlacer
    {
        /// <summary>配置プラグイン名。UI のコンボボックスと振り分けの両方で使う</summary>
        public const string PluginName = "ModItemExplorer";

        private const string ParentObjectName = "ModItemExplorer Model Parent";

        /// <summary>Unity の Default レイヤー番号(0)</summary>
        private const int DefaultLayer = 0;

        /// <summary>Unity のレイヤー番号の上限（cullingMask が 32bit のため 31 まで）</summary>
        private const int MaxLayer = 31;

        /// <summary>Charactor レイヤーの名前解決に失敗したときの番号</summary>
        private const int FallbackCharactorLayer = 10;

        /// <summary>COM3D2.5 のレイヤー名。2.0 と綴りが違う可能性があるため名前解決を挟む</summary>
        private const string CharactorLayerName = "Charactor";

        /// <summary>ギズモの大きさ。既定倍率では配置モデルに対して大きすぎるため縮めている</summary>
        public const float GizmoScale = 0.5f;

        /// <summary>選択中モデルのハイライト色。元色との間を往復させる</summary>
        private static readonly Color HighlightColor = new Color(0.4f, 1f, 0.4f, 1f);

        /// <summary>ハイライトの明滅周期(秒)</summary>
        private const float HighlightCycle = 1.2f;

        private static ModItemManager modItemManager => ModItemManager.instance;

        private static Config config => ConfigManager.instance.config;

        private static SelfModelPlacer _instance = null;
        public static SelfModelPlacer instance
            => _instance ?? (_instance = new SelfModelPlacer());

        // Config から復元した表示対象をギズモ側の初期状態にも反映しておく。
        // 復元前の既定値を掴まないよう、初回アクセスは ConfigManager.Init() より後である必要がある
        // (現状 ModItemExplorer.Initialize が configManager.Init() を最初に呼ぶため満たされている)
        private SelfModelPlacer()
        {
            ApplyGizmoTarget();
            ModelGizmoManager.instance.onGrabbed = OnGizmoGrabbed;
        }

        /// <summary>
        /// 掴んだギズモのモデルを選択状態へ合わせる。
        /// 管理外・逆引き不能なモデルでは現在の選択を保つ (掴んだ操作で選択が消えると困るため)。
        /// カメラは寄せない (掴んだ瞬間に視点が動くと操作が破綻するため)
        /// </summary>
        private void OnGizmoGrabbed(GameObject go)
        {
            var model = FindModelByGameObject(go);
            if (model == null)
            {
                return;
            }

            SetSelectedModel(model, focus: false);
        }

        private readonly List<StudioModelStatWrapper> _models = new List<StudioModelStatWrapper>();

        // 外部から追加された子オブジェクトを再読み込みで巻き込まないよう、生成した中身だけを追跡する。
        private readonly Dictionary<StudioModelStatWrapper, GameObject> _modelContents
            = new Dictionary<StudioModelStatWrapper, GameObject>();

        public bool CanReloadModel(StudioModelStatWrapper model)
        {
            GameObject content;
            return !isBatching && Owns(model) && model.obj is GameObject && (GameObject)model.obj != null
                && model.infoWrapper != null
                && string.Equals(Path.GetExtension(model.infoWrapper.fileName), MenuExtension, StringComparison.OrdinalIgnoreCase)
                && _modelContents.TryGetValue(model, out content) && content != null;
        }

        /// <summary>外側の配置オブジェクトを保ち、中身の読み込みに成功してから交換する。</summary>
        public bool ReloadModel(StudioModelStatWrapper model)
        {
            if (!CanReloadModel(model)) return false;

            var wrapper = (GameObject)model.obj;
            var oldContent = _modelContents[model];
            var resources = new List<UnityEngine.Object>();
            GameObject replacement = null;
            try
            {
                RuntimeAssetReload.RefreshSearchPath(model.infoWrapper.fileName);
                var script = ModelMenuScript.Load(model.infoWrapper.fileName);
                if (script == null || string.IsNullOrEmpty(script.modelFileName))
                    throw new InvalidOperationException("menuからモデルを取得できませんでした。");

                replacement = ModelMeshLoader.LoadMesh(script.modelFileName, oldContent.layer, resources);
                if (replacement == null)
                    throw new InvalidOperationException("モデルを読み込めませんでした。");
                replacement.SetActive(false);
                // 再読み込みでは欠損を黙って無視せず、失敗として旧モデルを保持する
                ApplyMenuChanges(replacement, script, resources, strict: true);
                SetLayerRecursively(replacement, oldContent.layer);
                replacement.transform.SetParent(wrapper.transform, false);
                replacement.transform.localPosition = oldContent.transform.localPosition;
                replacement.transform.localRotation = oldContent.transform.localRotation;
                replacement.transform.localScale = oldContent.transform.localScale;
            }
            catch (Exception e)
            {
                if (replacement != null) UnityEngine.Object.Destroy(replacement);
                DestroyAll(resources);
                MTEUtils.LogWarning("モデルの再読み込みに失敗しました。{0}", e.Message);
                MTEUtils.ShowDialog("モデルの再読み込みに失敗しました（元のモデルを保持）\n" + e.Message);
                return false;
            }

            // ここまでは元のモデルに触れない。ラッパーを残すため履歴・アタッチ・選択の参照も保たれる。
            EndHighlight();
            var wasActive = oldContent.activeSelf;
            oldContent.SetActive(false);
            oldContent.transform.SetParent(null, false);
            _modelContents[model] = replacement;
            List<UnityEngine.Object> oldResources;
            _disposables.TryGetValue(model, out oldResources);
            _disposables[model] = resources;
            replacement.SetActive(wasActive);
            UnityEngine.Object.Destroy(oldContent);
            if (oldResources != null) DestroyAll(oldResources);
            RefreshHighlight();
            MTEUtils.Log("モデルを再読み込みしました。{0}", model.infoWrapper.fileName);
            return true;
        }

        // Mesh / Material は GameObject を Destroy しても解放されないため、モデルごとに追跡して明示破棄する
        private readonly Dictionary<StudioModelStatWrapper, List<UnityEngine.Object>> _disposables
            = new Dictionary<StudioModelStatWrapper, List<UnityEngine.Object>>();

        private GameObject _parentGo = null;

        private ModelPlacementHistory _history = null;

        /// <summary>配置操作を SceneEditor の操作履歴へ積む窓口</summary>
        public ModelPlacementHistory history
            => _history ?? (_history = new ModelPlacementHistory(this));

        /// <summary>アタッチ先ボーンの定義</summary>
        public class AttachPoint
        {
            public string displayName;

            /// <summary>アタッチ先のボーン名。null は「なし」（ワールド配置）</summary>
            public string boneName;
        }

        /// <summary>アタッチ中のモデルの状態。復元用にメイドの guid とボーン名、またはアタッチ先モデル名を持つ</summary>
        public class AttachState
        {
            public string maidGuid;

            /// <summary>メイドのボーン名。モデルへのアタッチでは親モデル内のボーン名 (空なら原点。今は常に空)</summary>
            public string boneName;

            /// <summary>アタッチ先モデルの名前 (StudioModelStatWrapper.name)。メイドへのアタッチでは null</summary>
            public string parentModelName;
        }

        /// <summary>
        /// 定番のアタッチポイント。ボーン名は COM3D2.5 実機で GetBone が解決することを確認済み
        /// </summary>
        public static readonly List<AttachPoint> AttachPoints = new List<AttachPoint>
        {
            new AttachPoint { displayName = "なし", boneName = null },
            new AttachPoint { displayName = "原点", boneName = "Bip01" },
            new AttachPoint { displayName = "頭", boneName = "Bip01 Head" },
            new AttachPoint { displayName = "首", boneName = "Bip01 Neck" },
            new AttachPoint { displayName = "胸", boneName = "Bip01 Spine1a" },
            new AttachPoint { displayName = "右胸", boneName = "Mune_R" },
            new AttachPoint { displayName = "左胸", boneName = "Mune_L" },
            new AttachPoint { displayName = "骨盤", boneName = "Bip01 Pelvis" },
            new AttachPoint { displayName = "左肩", boneName = "Bip01 L UpperArm" },
            new AttachPoint { displayName = "右肩", boneName = "Bip01 R UpperArm" },
            new AttachPoint { displayName = "左肘", boneName = "Bip01 L Forearm" },
            new AttachPoint { displayName = "右肘", boneName = "Bip01 R Forearm" },
            new AttachPoint { displayName = "左手", boneName = "Bip01 L Hand" },
            new AttachPoint { displayName = "右手", boneName = "Bip01 R Hand" },
            new AttachPoint { displayName = "左腿", boneName = "Bip01 L Thigh" },
            new AttachPoint { displayName = "右腿", boneName = "Bip01 R Thigh" },
            new AttachPoint { displayName = "左膝", boneName = "Bip01 L Calf" },
            new AttachPoint { displayName = "右膝", boneName = "Bip01 R Calf" },
            new AttachPoint { displayName = "左足", boneName = "Bip01 L Foot" },
            new AttachPoint { displayName = "右足", boneName = "Bip01 R Foot" },
        };

        private readonly Dictionary<StudioModelStatWrapper, AttachState> _attachStates
            = new Dictionary<StudioModelStatWrapper, AttachState>();

        /// <summary>
        /// モデルごとのオイラー角キャッシュ。
        /// Quaternion.eulerAngles は同じ回転を表す複数の解から 0〜360 の 1 つを返すだけなので、
        /// そのまま表示すると ±90 跨ぎや 360 周回で数値が飛ぶ。前フレームの値に最も近い解を
        /// 選び直して保持することで、表示・編集用に連続なオイラー角を得る。
        /// 回転そのものは Transform を正としこちらから書き戻さない
        /// (オイラー角の和は回転の合成と一致せず、書き戻すとギズモが決めた姿勢とずれるため)
        /// </summary>
        private class RotationCache
        {
            public Quaternion rotation;
            public Vector3 eulerAngles;
        }

        private readonly Dictionary<StudioModelStatWrapper, RotationCache> _rotationCaches
            = new Dictionary<StudioModelStatWrapper, RotationCache>();

        /// <summary>ハイライト中のマテリアルと、書き戻し用の元の色</summary>
        private class HighlightTarget
        {
            public Material material;
            public Color originalColor;
        }

        private readonly List<HighlightTarget> _highlightTargets = new List<HighlightTarget>();

        /// <summary>ギズモの操作種別。None はギズモ自体を隠す</summary>
        public enum GizmoDragType
        {
            None,
            Move,
            Rotate,
            Scale,
        }

        private GizmoDragType _dragType = GizmoDragType.Move;

        /// <summary>
        /// ギズモの操作種別。誤操作防止のため移動/回転/拡縮は排他で1つだけ有効にする
        /// </summary>
        public GizmoDragType dragType
        {
            get => _dragType;
            set
            {
                if (_dragType == value)
                {
                    return;
                }

                _dragType = value;
                ApplyDragType();
            }
        }

        /// <summary>
        /// ギズモを表示する対象。多数配置するとギズモが重なって選びづらくなるため、
        /// 選択中のモデルだけに絞れるようにしている。設定は Config に永続化する
        /// </summary>
        public GizmoTargetType gizmoTargetType
        {
            get => config.gizmoTargetType;
            set
            {
                if (config.gizmoTargetType == value)
                {
                    return;
                }

                config.gizmoTargetType = value;
                config.dirty = true;
                ApplyGizmoTarget();
            }
        }

        /// <summary>現在の表示対象設定と選択状態をギズモへ反映する</summary>
        private void ApplyGizmoTarget()
        {
            var selectedOnly = gizmoTargetType == GizmoTargetType.Selected;
            ModelGizmoManager.instance.SetVisibleTarget(
                selectedOnly, selectedOnly ? selectedModel?.obj as GameObject : null);
        }

        private bool _useLocalSpace = true;

        /// <summary>ギズモの軸空間 (true = Local)。SceneEditor 在席時は GizmoToolClient と双方向同期する</summary>
        public bool useLocalSpace
        {
            get => _useLocalSpace;
            set
            {
                if (_useLocalSpace == value)
                {
                    return;
                }

                _useLocalSpace = value;
                ModelGizmoManager.instance.SetUseLocalSpace(value);
            }
        }

        private StudioModelStatWrapper _selectedModel = null;

        /// <summary>
        /// 操作対象として選択中のモデル。破棄済みなら null に戻す。
        /// UI 側（ModelOperationWindow）はこの値を参照するだけにして、選択の実体をここに一元化する
        /// </summary>
        public StudioModelStatWrapper selectedModel
        {
            get
            {
                var go = _selectedModel?.obj as GameObject;
                if (go == null && _selectedModel != null)
                {
                    // DeleteModel を通らずに破棄された場合もここで検知する。
                    // ギズモの表示対象は破棄済みの GameObject を持ち続けるため併せて更新する
                    // (ApplyGizmoTarget から再入するが、この時点で _selectedModel は null なので再帰しない)
                    _selectedModel = null;
                    ApplyGizmoTarget();
                }
                return _selectedModel;
            }
            set => SetSelectedModel(value, focus: true);
        }

        /// <summary>
        /// 選択中モデルを切り替える。focus = true なら SceneEditor の SceneView カメラを対象へ寄せる
        /// </summary>
        private void SetSelectedModel(StudioModelStatWrapper value, bool focus)
        {
            // 他プラグイン配置分は対象外。ハイライトでマテリアルを書き換えてしまうため弾く
            if (value != null && !Owns(value))
            {
                return;
            }

            // 破棄済み判定のある getter ではなくフィールドと比べる。
            // 破棄済みモデルから null への切替もハイライト解除として通す必要があるため
            if (_selectedModel == value)
            {
                return;
            }

            var previousGo = _selectedModel?.obj as GameObject;

            // 同期が SceneEditor の onSelectionChanged 経由で OnHostSelectionChanged として
            // 戻ってきたときに同値判定で止まるよう、同期より先に代入しておく
            _selectedModel = value;
            RefreshHighlight();
            ApplyGizmoTarget();
            SyncSelectionToHost(previousGo, focus);
        }

        private bool _isModelEditMode = false;

        /// <summary>
        /// モデル編集モード中か。ModelOperationWindow が毎フレーム代入する。
        /// ギズモの表示条件であり、ハイライトの有効条件も兼ねる。
        /// 操作ウィンドウの開閉とは独立させる（閉じていてもギズモは操作できるべきなので）
        /// </summary>
        public bool isModelEditMode
        {
            get => _isModelEditMode;
            set
            {
                if (_isModelEditMode == value)
                {
                    return;
                }

                _isModelEditMode = value;
                ApplyDragType();
                RefreshHighlight();
            }
        }

        /// <summary>
        /// 選択モデル配下の _Color を持つマテリアルを記録する。
        /// マテリアルはモデルごとに生成されるため、書き換えても他モデルには波及しない
        /// </summary>
        private void BeginHighlight(StudioModelStatWrapper model)
        {
            // ラッパー直下には別モデルがアタッチされうるため、モデルの中身だけを対象にする
            GameObject content;
            if (model == null || !_modelContents.TryGetValue(model, out content) || content == null)
            {
                return;
            }

            foreach (var renderer in content.GetComponentsInChildren<Renderer>(true))
            {
                // materials は複製を作ってしまうため sharedMaterials を使う
                foreach (var material in renderer.sharedMaterials)
                {
                    if (material == null || !material.HasProperty("_Color"))
                    {
                        continue;
                    }

                    _highlightTargets.Add(new HighlightTarget
                    {
                        material = material,
                        originalColor = material.GetColor("_Color"),
                    });
                }
            }
        }

        /// <summary>
        /// 記録した元の色を書き戻す。モデル破棄が先行してマテリアルが消えている場合はスキップする
        /// </summary>
        private void EndHighlight()
        {
            foreach (var target in _highlightTargets)
            {
                if (target.material != null)
                {
                    target.material.SetColor("_Color", target.originalColor);
                }
            }

            _highlightTargets.Clear();
        }

        /// <summary>
        /// 選択状態と編集モードからハイライト対象を取り直す。
        /// 旧対象の色は必ず書き戻してから張り直すので、解除漏れの経路を作らない。
        /// 設定の即時反映のため public にしている
        /// </summary>
        public void RefreshHighlight()
        {
            EndHighlight();

            if (_isModelEditMode && config.modelSelectHighlight)
            {
                BeginHighlight(selectedModel);
            }
        }

        /// <summary>
        /// ハイライト色を毎フレーム更新する。
        /// アルファは元の値のままにする（Lighted_Trans で透明度が明滅するのを避けるため）
        /// </summary>
        private void UpdateHighlight()
        {
            if (_highlightTargets.Count == 0)
            {
                return;
            }

            var t = (Mathf.Sin(Time.time * Mathf.PI * 2f / HighlightCycle) + 1f) * 0.5f;

            foreach (var target in _highlightTargets)
            {
                if (target.material == null)
                {
                    continue;
                }

                var color = Color.Lerp(target.originalColor, HighlightColor, t);
                color.a = target.originalColor.a;
                target.material.SetColor("_Color", color);
            }
        }

        // ---- SceneEditor の選択連携 ----

        // 登録の再試行間隔 (フレーム)。ホスト型の解決は毎フレーム行うほど安くはない
        private const int SelectionRetryIntervalFrames = 60;
        // int.MinValue だと frame - _lastSelectionAttemptFrame がオーバーフローして負になり、
        // リトライガードが恒久的に成立して一度も登録を試行しなくなる
        private int _lastSelectionAttemptFrame = -SelectionRetryIntervalFrames;

        // ModelSelectClient へ購読済みか。接続の再試行と初期同期はクライアント側が持つため、
        // ここでの購読は 1 回きりでよい。
        // このクラスはプラグイン常駐のシングルトンで破棄されないため Unsubscribe は行わない
        // (Inspector / ModelProvider の登録も同様に解除しない)
        private bool _modelSelectSubscribed;

        /// <summary>
        /// SceneEditor への接続（選択中モデルの購読と Inspector 描画・モデル提供の登録）を行う。
        /// Inspector / ModelProvider のホストは後からロードされる可能性があるため、
        /// そろうまで一定間隔で再試行する（ModelGizmoManager のホスト登録と同じパターン）
        /// </summary>
        private void TryRegisterHostConnections()
        {
            if (_modelSelectSubscribed && _inspectorHandle != null && _modelProviderHandle != null)
            {
                return;
            }

            var frame = Time.frameCount;
            if (frame - _lastSelectionAttemptFrame < SelectionRetryIntervalFrames)
            {
                return;
            }
            _lastSelectionAttemptFrame = frame;

            TryRegisterInspector();
            TryRegisterModelProvider();

            // 購読はホスト不在でも保持され、接続できた時点で現在の選択が 1 回プッシュされる。
            // ホスト側は選択オブジェクトを「提供中モデルの一覧」から逆引きしてモデルへ写像するため、
            // モデル提供の登録が済むまで購読しない (済む前に購読すると初期同期で
            // 自分のモデルが解決されず null が流れる)
            if (!_modelSelectSubscribed && _modelProviderHandle != null)
            {
                ModelSelectClient.Subscribe(OnHostSelectionChanged);
                _modelSelectSubscribed = true;
            }
        }

        // SceneEditor の InspectorHost へ登録済みか。SceneEditor は後からロードされる可能性があるため
        // 成功するまで再試行する (選択購読の再試行間隔に相乗りする)
        private object _inspectorHandle;

        // SceneEditor の ModelProviderHost へ登録済みか。SceneEditor は後からロードされる
        // 可能性があるため成功するまで再試行する (選択購読の再試行間隔に相乗りする)
        private object _modelProviderHandle;
        private ModelInspectorDrawer _inspectorDrawer;

        /// <summary>
        /// Inspector への委譲描画が実際に効いているか。
        /// InspectorHostClient.isAvailable はホスト側 API を解決できたかを表すだけで、
        /// 登録自体は失敗しうる。委譲を前提に自前の UI を隠す側はこちらを見ること。
        /// 行の登録 (RegisterRows) でも true になる。その場合 Transform・アタッチはホストの共通表示に出る
        /// </summary>
        public bool isInspectorRegistered => _inspectorHandle != null;

        /// <summary>
        /// SceneEditor Inspector へ管理モデルの委譲描画を登録する。
        /// SceneEditor 不在時は InspectorHostClient が無効を返すため何もしない
        /// </summary>
        private void TryRegisterInspector()
        {
            if (_inspectorHandle != null || !InspectorHostClient.isAvailable)
            {
                return;
            }

            if (_inspectorDrawer == null)
            {
                _inspectorDrawer = new ModelInspectorDrawer();
            }

            if (InspectorHostClient.isRowsDrawAvailable)
            {
                // 共通のモデル表示 (ヘッダー・管理行・アタッチ・Transform) はホストが描く。
                // こちらは固有のレイヤー行だけを末尾へ足す
                _inspectorHandle = InspectorHostClient.RegisterRows(
                    "ModItemExplorer",
                    _inspectorDrawer.CanDraw,
                    _inspectorDrawer.DrawRows);

                // ホストが共通表示を描かない間の代替として全面委譲も併用する (切り分けは canDraw 側)
                if (_inspectorHandle != null)
                {
                    var fallbackHandle = InspectorHostClient.Register(
                        "ModItemExplorer",
                        _inspectorDrawer.CanDrawWhenHostDoesNot,
                        _inspectorDrawer.Draw,
                        drawsHeader: true);
                    if (fallbackHandle == null)
                    {
                        // 行だけ登録済みだと操作ウィンドウが自前のアタッチ行を隠し、
                        // ホストが描かない間にアタッチ行がどこにも出ない。両方そろうまで未登録として再試行する
                        InspectorHostClient.Unregister(_inspectorHandle);
                        _inspectorHandle = null;
                    }
                }
            }
            else
            {
                // 行の委譲に対応していない旧ホストへは、内容を丸ごと描く従来の登録にする
                _inspectorHandle = InspectorHostClient.Register(
                    "ModItemExplorer",
                    _inspectorDrawer.CanDraw,
                    _inspectorDrawer.Draw,
                    // ヘッダー行を自前のスクロールビュー内へ描き、内容と一緒にスクロールさせる。
                    // 対応していない旧ホストへは Register 側が従来どおりの登録へ倒す
                    drawsHeader: true);
            }

            if (_inspectorHandle != null)
            {
                MTEUtils.LogDebug("SelfModelPlacer: InspectorHost へ登録しました");
            }
        }

        /// <summary>
        /// SceneEditor のボーン編集等へ配置モデルの一覧を提供する。
        /// SceneEditor 不在時は ModelProviderClient が無効を返すため何もしない
        /// </summary>
        private void TryRegisterModelProvider()
        {
            if (_modelProviderHandle != null || !ModelProviderClient.isAvailable)
            {
                return;
            }

            _modelProviderHandle = ModelProviderClient.Register(
                "ModItemExplorer",
                GetProvidedModels,
                GetProvidedModelName);

            if (_modelProviderHandle != null)
            {
                MTEUtils.LogDebug("SelfModelPlacer: ModelProviderHost へ登録しました");
            }
        }

        /// <summary>配置中モデルのルート GameObject 一覧 (MTE 配置分も含む)</summary>
        private List<GameObject> GetProvidedModels()
        {
            var result = new List<GameObject>();
            foreach (var model in ModelPlacerManager.instance.modelList)
            {
                var go = model.obj as GameObject;
                if (go != null)
                {
                    result.Add(go);
                }
            }
            return result;
        }

        /// <summary>
        /// GameObject からモデルの表示名を逆引きする。管理外なら null (ホスト側が GO 名で表示)。
        /// 名前はモデル操作ウィンドウの一覧と同じ規則で解決する
        /// </summary>
        private string GetProvidedModelName(GameObject go)
        {
            if (go == null)
            {
                return null;
            }

            foreach (var model in ModelPlacerManager.instance.modelList)
            {
                if ((model.obj as GameObject) == go)
                {
                    return modItemManager.GetModelDisplayName(model);
                }
            }
            return null;
        }

        /// <summary>
        /// 選択状態を SceneEditor へ反映する。Inspector に選択として表示されるが、
        /// ギズモは常に ModelGizmoManager 側を使うため showGizmo = false で抑止する。
        /// focus = true なら SceneView のカメラを選択対象へ寄せる。
        /// SceneEditor 不在・連携設定 OFF のときは反映されないが、こちらの選択はそのまま保持する
        /// </summary>
        private void SyncSelectionToHost(GameObject previousGo, bool focus)
        {
            var go = _selectedModel?.obj as GameObject;
            if (go != null)
            {
                ModelSelectClient.TrySelectModel(go, showGizmo: false, focus: focus);
            }
            else if (previousGo != null && ModelSelectClient.selectedModel == previousGo)
            {
                // 自分が選ばせたモデルだけ解除する。
                // SceneEditor 側でユーザーが選び直した別モデルの選択は奪わない
                ModelSelectClient.TrySelectModel(null);
            }
        }

        /// <summary>
        /// SceneEditor 側の選択中モデルの変化を追従する。自プラグイン管理のモデルなら選択し、
        /// それ以外（他プラグインのモデル・モデル以外への切替・選択解除）なら選択を外す。
        /// 自分の TrySelectModel もエコーされるが、SetSelectedModel の同値判定で止まる
        /// </summary>
        private void OnHostSelectionChanged(GameObject go)
        {
            // 例外はクライアント側でも握り潰されるが、ログを自前の文脈付きで残すため
            // ここでも捕捉する
            try
            {
                // ホスト発の選択はホスト側でカメラ制御済みなので、こちらからフォーカスし直さない
                SetSelectedModel(FindModelByGameObject(go), focus: false);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("SceneEditor の選択変更の反映に失敗しました");
                MTEUtils.LogException(e);
            }
        }

        /// <summary>配置済みモデルを GameObject から逆引きする。管理外なら null</summary>
        public StudioModelStatWrapper FindModelByGameObject(GameObject go)
        {
            if (go == null)
            {
                return null;
            }

            foreach (var model in _models)
            {
                if ((model.obj as GameObject) == go)
                {
                    return model;
                }
            }
            return null;
        }

        /// <summary>
        /// 配置中のモデル一覧。呼び出し側の走査中に増減しても壊れないようコピーを返す。
        /// 要素の Wrapper は配置中ずっと同一インスタンスであること（ツリー側が参照比較で追従するため）
        /// </summary>
        public List<StudioModelStatWrapper> modelList
            => new List<StudioModelStatWrapper>(_models);

        /// <summary>配置中のモデル数。有無の判定だけならコピーを作らずに済む</summary>
        public int modelCount => _models.Count;

        /// <summary>
        /// .menu アイテムをシーンに配置し、生成したモデルを返す（失敗時は null）。
        /// group は呼び出し側の採番をヒントとして受け取るが、名前の一意性は内部で採り直して保証する
        /// </summary>
        public StudioModelStatWrapper CreateModel(string fileName, int group, bool visible)
        {
            GameObject modelGo = null;
            var disposables = new List<UnityEngine.Object>();

            try
            {
                var script = ModelMenuScript.Load(fileName);
                if (script == null || string.IsNullOrEmpty(script.modelFileName))
                {
                    MTEUtils.LogWarning("menuの解析に失敗しました。{0}", fileName);
                    return null;
                }

                modelGo = ModelMeshLoader.LoadMesh(script.modelFileName, GetModelLayer(), disposables);
                if (modelGo == null)
                {
                    DestroyAll(disposables);
                    return null;
                }

                ApplyMenuChanges(modelGo, script, disposables);

                return RegisterCreatedModel(modelGo, fileName, group, visible, disposables);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("モデルの配置に失敗しました。{0}", fileName);
                MTEUtils.LogException(e);

                // 登録前に失敗した分は誰からも参照されず削除もできなくなるため、ここで片付ける
                if (modelGo != null)
                {
                    UnityEngine.Object.Destroy(modelGo);
                }
                DestroyAll(disposables);

                return null;
            }
        }

        /// <summary>
        /// nei 由来の背景オブジェクト (.asset_bg) をシーンに配置し、生成したモデルを返す（失敗時は null）。
        /// ラッパー生成以降は CreateModel と同じ扱いにする
        /// </summary>
        public StudioModelStatWrapper CreateBgObject(string assetBundleName, int group, bool visible)
        {
            GameObject modelGo = null;

            try
            {
                var prefab = BgObjectAssetLoader.LoadPrefab(assetBundleName);
                if (prefab == null)
                {
                    return null;
                }

                modelGo = UnityEngine.Object.Instantiate(prefab);
                SetLayerRecursively(modelGo, GetModelLayer());

                var fileName = assetBundleName + BgObjectAssetLoader.AssetBgExtension;

                // Mesh/Material はアセットバンドル所有のため破棄対象に積まない。
                // 破棄すると同じバンドルから作った他インスタンスまで壊れる
                return RegisterCreatedModel(
                    modelGo, fileName, group, visible, new List<UnityEngine.Object>(),
                    keepPrefabTransform: true);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("背景オブジェクトの配置に失敗しました。{0}", assetBundleName);
                MTEUtils.LogException(e);

                if (modelGo != null)
                {
                    UnityEngine.Object.Destroy(modelGo);
                }

                return null;
            }
        }

        /// <summary>
        /// 公式 BG プレハブ（アセットバンドル / Resources）を配置する。
        /// 見つからなければ .menu 経路へフォールバックする
        /// </summary>
        public StudioModelStatWrapper CreateGameModel(string assetName, int group, bool visible)
        {
            GameObject modelGo = null;
            try
            {
                // 公式の prefab 行と同名のアセットバンドルが実在する (シンプルテーブル等) ため、
                // prefab 行ではゲームの PhotoBGObjectData.Instantiate と同じく prefab を先に探す
                var isOfficialPrefab = IsOfficialPhotoPrefabName(assetName);
                GameObject sourceObj = null;
                if (!isOfficialPrefab)
                {
                    sourceObj = GameMain.Instance.BgMgr.CreateAssetBundle(assetName);
                }
#if COM3D25
                // 2.5 は新ボディ向けの差し替え prefab を持つものがあり、ゲームの
                // PhotoBGObjectData.Instantiate もこちらを先に探す
                if (!sourceObj)
                {
                    sourceObj = Resources.Load<GameObject>("Prefab/" + assetName + "_for25");
                }
#endif
                if (!sourceObj)
                {
                    sourceObj = Resources.Load<GameObject>("Prefab/" + assetName);
                }
                if (!sourceObj)
                {
                    sourceObj = Resources.Load<GameObject>("BG/" + assetName);
                }
                if (!sourceObj)
                {
                    return CreateModel(assetName, group, visible);
                }

                modelGo = UnityEngine.Object.Instantiate(sourceObj);
                modelGo.name = assetName;
                SetLayerRecursively(modelGo, GetModelLayer());
                PrepareGamePrefabInstance(modelGo);

                // Mesh/Material はアセットバンドル / Resources 所有のため破棄対象に積まない
                return RegisterCreatedModel(
                    modelGo, assetName, group, visible, new List<UnityEngine.Object>(),
                    keepPrefabTransform: true);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("公式BGモデルの配置に失敗しました。{0}", assetName);
                MTEUtils.LogException(e);
                if (modelGo != null)
                {
                    UnityEngine.Object.Destroy(modelGo);
                }
                return null;
            }
        }

        /// <summary>
        /// 公式 prefab を複製した直後に、影・当たり判定・パーティクルの既定をスタジオ配置向けに整える
        /// </summary>
        private static void PrepareGamePrefabInstance(GameObject modelGo)
        {
            foreach (var renderer in modelGo.GetComponentsInChildren<Renderer>())
            {
                if (renderer != null && renderer.gameObject.name.Contains("castshadow"))
                {
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                }
            }
            foreach (var collider in modelGo.GetComponentsInChildren<Collider>())
            {
                if (collider != null)
                {
                    collider.enabled = false;
                }
            }
            foreach (var particle in modelGo.GetComponentsInChildren<ParticleSystem>())
            {
                if (particle != null)
                {
                    var main = particle.main;
                    main.loop = true;
                }
            }
        }

        /// <summary>フォトモードの背景オブジェクト一覧で prefab として宣言されている名前か</summary>
        private static bool IsOfficialPhotoPrefabName(string assetName)
        {
            var dataList = PhotoBGObjectData.data;
            if (dataList == null)
            {
                return false;
            }

            foreach (var data in dataList)
            {
                if (data != null && string.Equals(
                    data.create_prefab_name, assetName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// マイルームカスタムの配置オブジェクトを配置する。
        /// fileName は "MYR_&lt;id&gt;" 形式で、SceneEditor 側の名前解決もこの形を前提にしている
        /// </summary>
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
            {
                MTEUtils.LogWarning("マイルームオブジェクトの配置に失敗しました。id={0}", myRoomId);
                MTEUtils.LogException(e);
                if (modelGo != null)
                {
                    UnityEngine.Object.Destroy(modelGo);
                }
                return null;
            }
        }

        /// <summary>
        /// 生成済みの modelGo をラッパーで包んでシーンへ据え、配置中モデルとして登録する。
        /// menu 経路 (CreateModel) と prefab 経路 (CreateBgObject / CreateGameModel / CreateMyRoomObject) の共通後半部分。
        /// 途中で失敗した場合はラッパーだけ片付けて呼び出し側へ投げ返す
        /// (modelGo と disposables の後始末は生成した側の責務)。
        /// keepPrefabTransform: true なら modelGo のローカル変換を prefab のまま残す。公式の背景オブジェクトは
        /// prefab ルートに X -90 度の回転や拡縮・位置オフセットを持つため、リセットすると横倒しになる
        /// </summary>
        private StudioModelStatWrapper RegisterCreatedModel(
            GameObject modelGo,
            string fileName,
            int group,
            bool visible,
            List<UnityEngine.Object> disposables,
            bool keepPrefabTransform = false)
        {
            // ギズモ操作でモデル内部の Transform を壊さないよう、ラッパー越しに動かす
            var resolvedGroup = ResolveGroup(fileName, group);
            var modelName = GetModelName(fileName, resolvedGroup);
            var wrapperGo = new GameObject(modelName);

            try
            {
                wrapperGo.transform.SetParent(GetOrCreateParent().transform, false);
                wrapperGo.transform.position = GetDefaultPosition();
                modelGo.transform.SetParent(wrapperGo.transform, false);
                if (!keepPrefabTransform)
                {
                    modelGo.transform.localPosition = Vector3.zero;
                    modelGo.transform.localRotation = Quaternion.identity;
                    modelGo.transform.localScale = Vector3.one;
                }

                AddGizmo(wrapperGo);
                wrapperGo.SetActive(visible);

                var wrapper = new StudioModelStatWrapper
                {
                    original = null,
                    group = resolvedGroup,
                    name = modelName,
                    displayName = modelName,
                    obj = wrapperGo,
                    pluginName = PluginName,
                    visible = visible,
                    infoWrapper = new OfficialObjectInfoWrapper
                    {
                        fileName = fileName,
                        label = fileName,
                    },
                };

                _models.Add(wrapper);
                _disposables[wrapper] = disposables;
                _modelContents[wrapper] = modelGo;

                // 一括操作中は選択の切り替えも履歴の登録も行わない（Undo 履歴を汚さないため）
                if (!isBatching)
                {
                    if (visible)
                    {
                        ModItemManager.instance.CaptureMissingThumbnail(fileName, modelGo);
                    }
                    selectedModel = wrapper;

                    history.RegisterCreate(wrapper, history.TryCaptureState(wrapper));
                }

                return wrapper;
            }
            catch
            {
                UnityEngine.Object.Destroy(wrapperGo);
                throw;
            }
        }

        /// <summary>
        /// GameObject とその全子孫のレイヤーを設定する。
        /// menu 経路 (ModelMeshLoader) が生成したボーンごとにレイヤーを設定しているのに合わせる
        /// </summary>
        private static void SetLayerRecursively(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform)
            {
                SetLayerRecursively(child.gameObject, layer);
            }
        }

        /// <summary>
        /// 毎フレーム呼ぶ。ギズモ操作による回転をオイラー角キャッシュへ連続な値として取り込む
        /// </summary>
        public void Update()
        {
            TryRegisterHostConnections();
            UpdateGizmoKeyInput();
            UpdateGizmoToolSync();
            ModelGizmoManager.instance.Update();

            foreach (var model in _models)
            {
                var go = model.obj as GameObject;
                if (go == null)
                {
                    continue;
                }

                var t = go.transform;
                var cache = GetOrCreateRotationCache(model, t);

                // 前フレームから変わっていなければ何もしない（== は近似比較）
                if (t.localRotation == cache.rotation)
                {
                    continue;
                }

                cache.eulerAngles = ContinuousEuler(t.localRotation, cache.eulerAngles);
                cache.rotation = t.localRotation;
            }

            // オイラー角の確定後に見ないと、回転の差分を過渡状態のまま拾ってしまう
            history.UpdateTransformAggregation(_models, isModelEditMode);

            UpdateHighlight();
        }

        /// <summary>モデルのオイラー角（キャッシュ値）。UI 表示・編集はこれを使う</summary>
        public Vector3 GetEulerAngles(StudioModelStatWrapper model)
        {
            var go = model?.obj as GameObject;
            if (go == null)
            {
                return Vector3.zero;
            }
            return GetOrCreateRotationCache(model, go.transform).eulerAngles;
        }

        /// <summary>モデルのオイラー角を設定し、Transform に反映する</summary>
        public void SetEulerAngles(StudioModelStatWrapper model, Vector3 eulerAngles)
        {
            var go = model?.obj as GameObject;
            if (go == null)
            {
                return;
            }

            var cache = GetOrCreateRotationCache(model, go.transform);
            cache.eulerAngles = eulerAngles;
            cache.rotation = Quaternion.Euler(eulerAngles);
            go.transform.localRotation = cache.rotation;
        }

        private RotationCache GetOrCreateRotationCache(StudioModelStatWrapper model, Transform t)
        {
            RotationCache cache;
            if (!_rotationCaches.TryGetValue(model, out cache))
            {
                cache = new RotationCache
                {
                    rotation = t.localRotation,
                    eulerAngles = t.localEulerAngles,
                };
                _rotationCaches[model] = cache;
            }
            return cache;
        }

        /// <summary>
        /// rotation を表すオイラー角のうち、prev に最も近いものを返す。
        /// Quaternion.Euler へ戻せば必ず元の回転に一致する (表現を選び直すだけで丸めない)
        /// </summary>
        private static Vector3 ContinuousEuler(Quaternion rotation, Vector3 prev)
        {
            var euler = rotation.eulerAngles;
            // 同じ回転を表すもう 1 つの解。Unity の合成順 Z→X→Y では X が中間軸のため、
            // X だけ 180-x となり Y/Z は +180 する。ジンバル付近ではこちらが前フレームに近い
            var mirrored = new Vector3(180f - euler.x, euler.y + 180f, euler.z + 180f);

            var nearestEuler = NearestEuler(euler, prev);
            var nearestMirrored = NearestEuler(mirrored, prev);
            return (nearestEuler - prev).sqrMagnitude <= (nearestMirrored - prev).sqrMagnitude
                ? nearestEuler
                : nearestMirrored;
        }

        /// <summary>各成分を 360 度単位でずらし、prev に最も近い値へ揃える</summary>
        private static Vector3 NearestEuler(Vector3 euler, Vector3 prev)
        {
            return new Vector3(
                prev.x + Mathf.DeltaAngle(prev.x, euler.x),
                prev.y + Mathf.DeltaAngle(prev.y, euler.y),
                prev.z + Mathf.DeltaAngle(prev.z, euler.z));
        }

        /// <summary>
        /// モデルのアタッチ状態を返す。未アタッチなら null
        /// </summary>
        public AttachState GetAttachState(StudioModelStatWrapper model)
        {
            AttachState state;
            return model != null && _attachStates.TryGetValue(model, out state) ? state : null;
        }

        /// <summary>
        /// 現在のアタッチ先が AttachPoints の何番目か。未アタッチ・該当なしは 0 (なし)
        /// </summary>
        public int GetAttachPointIndex(StudioModelStatWrapper model)
        {
            var state = GetAttachState(model);
            if (state == null || state.parentModelName != null)
            {
                return 0;
            }
            return Mathf.Max(0, AttachPoints.FindIndex(p => p.boneName == state.boneName));
        }

        /// <summary>メイドの部位へ付いていればそのメイド。モデルへのアタッチ中・未アタッチ・メイド不在は null</summary>
        public Maid GetAttachedMaid(StudioModelStatWrapper model)
        {
            var state = GetAttachState(model);
            if (state == null || state.parentModelName != null || string.IsNullOrEmpty(state.maidGuid))
            {
                return null;
            }
            return GameMain.Instance.CharacterMgr.GetMaid(state.maidGuid);
        }

        /// <summary>SceneEditor 側のモデルのタイムラインレイヤー名 (AutoEditModeClient / TimelineLayerGateClient へ渡す)</summary>
        internal const string ModelTimelineLayerName = "ModelTimelineLayer";

        /// <summary>
        /// UI からの付け替え。SceneEditor の編集モードへ入ってから付け替える
        /// (編集モード外はタイムラインが毎フレーム再生値を書き戻し、付け替えが元に戻るため)。
        /// SceneEditor から来る付け替え (AttachByBoneName) では呼ばないこと
        /// </summary>
        public void AttachFromUI(StudioModelStatWrapper model, Maid maid, AttachPoint point)
        {
            AutoEditModeClient.Enter(ModelTimelineLayerName);
            Attach(model, maid, point);
        }

        /// <summary>
        /// モデルをメイドのボーンにアタッチする。point.boneName が null ならワールドに戻す。
        /// 切替時はローカル位置・回転をリセットしてボーン直上に置く。
        /// ただしモデルへのアタッチから外してワールドへ戻すときは、ワールド姿勢を保つ
        /// </summary>
        public void Attach(StudioModelStatWrapper model, Maid maid, AttachPoint point)
        {
            if (!Owns(model))
            {
                return;
            }

            var go = model.obj as GameObject;
            if (go == null)
            {
                return;
            }

            // 付け替えでローカル値が変わるため、履歴の控えは Transform ごと取る
            var historyState = history.TryCaptureState(model);

            // モデルへのアタッチはワールド姿勢を保って付けるので、外すときも保つ。
            // 原点へリセットすると付けて外すだけで位置と見た目の大きさが変わってしまう
            var keepWorld = GetParentModel(model) != null;

            Transform parent;
            if (point != null && point.boneName != null)
            {
                var bone = maid != null ? maid.body0.GetBone(point.boneName) : null;
                if (bone == null)
                {
                    MTEUtils.LogWarning("アタッチ先ボーンが見つかりません。{0}", point.boneName);
                    return;
                }

                parent = bone;
                keepWorld = false;
                _attachStates[model] = new AttachState
                {
                    maidGuid = maid.status.guid,
                    boneName = point.boneName,
                };
            }
            else
            {
                parent = GetOrCreateParent().transform;
                _attachStates.Remove(model);
            }

            if (keepWorld)
            {
                ReparentKeepingWorld(model, go, parent);
            }
            else
            {
                ReparentAndReset(model, go, parent);
            }

            if (!isBatching)
            {
                history.RegisterAttach(model, historyState);
            }
        }

        public StudioModelStatWrapper FindModelByName(string name)
        {
            return string.IsNullOrEmpty(name) ? null : _models.Find(m => m.name == name);
        }

        /// <summary>アタッチ先のモデル。モデルへアタッチしていなければ null</summary>
        public StudioModelStatWrapper GetParentModel(StudioModelStatWrapper model)
        {
            var state = GetAttachState(model);
            return state != null ? FindModelByName(state.parentModelName) : null;
        }

        /// <summary>循環したデータでも止まるよう、親をたどる深さの上限</summary>
        private const int MaxAttachDepth = 64;

        /// <summary>model を parent へ付けられるか。自分自身・自分の子孫・管理外のモデルは不可</summary>
        public bool CanAttachToModel(StudioModelStatWrapper model, StudioModelStatWrapper parent)
        {
            if (!Owns(model) || !Owns(parent) || model == parent || !(parent.obj is GameObject))
            {
                return false;
            }

            var current = parent;
            for (var depth = 0; depth < MaxAttachDepth && current != null; depth++)
            {
                if (current == model)
                {
                    return false;
                }
                current = GetParentModel(current);
            }
            return true;
        }

        /// <summary>UI からモデルへ付け替える。AttachFromUI と同じく先に SceneEditor の編集モードへ入る</summary>
        public void AttachToModelFromUI(StudioModelStatWrapper model, StudioModelStatWrapper parent)
        {
            AutoEditModeClient.Enter(ModelTimelineLayerName);
            AttachToModel(model, parent, "");
        }

        /// <summary>
        /// モデルを別のモデルへアタッチする。boneName は親モデル内のボーン名だが、今は原点 (空) だけに対応する。
        /// メイドへのアタッチと違い、ワールド位置・回転・見た目の拡縮を保ったまま付け替える。付けられなければ何もせず false
        /// </summary>
        public bool AttachToModel(StudioModelStatWrapper model, StudioModelStatWrapper parent, string boneName)
        {
            var go = Owns(model) ? model.obj as GameObject : null;
            if (go == null)
            {
                return false;
            }

            if (!CanAttachToModel(model, parent))
            {
                MTEUtils.LogWarning("このモデルにはアタッチできません。{0} → {1}",
                    model.displayName, parent != null ? parent.displayName : "(なし)");
                return false;
            }

            if (!string.IsNullOrEmpty(boneName))
            {
                MTEUtils.LogWarning("モデル内のボーンへのアタッチには未対応のため、原点へ付けます。{0}", boneName);
            }

            var historyState = history.TryCaptureState(model);
            _attachStates[model] = new AttachState { parentModelName = parent.name, boneName = "" };
            ReparentKeepingWorld(model, go, ((GameObject)parent.obj).transform);

            if (!isBatching)
            {
                history.RegisterAttach(model, historyState);
            }
            return true;
        }

        /// <summary>付け替え先の直下に置き、ローカル位置・回転をリセットする。拡縮はアタッチ後も見た目を保つため維持する</summary>
        private void ReparentAndReset(StudioModelStatWrapper model, GameObject go, Transform parent)
        {
            go.transform.SetParent(parent, false);
            go.transform.localPosition = Vector3.zero;
            // 回転はキャッシュ経由でリセットし、UI 表示との整合を保つ
            SetEulerAngles(model, Vector3.zero);
        }

        /// <summary>付け替え先の直下へ、ワールド位置・回転・見た目の拡縮を保ったまま移す</summary>
        private void ReparentKeepingWorld(StudioModelStatWrapper model, GameObject go, Transform parent)
        {
            go.transform.SetParent(parent, true);
            // ローカル回転が変わるので、古いオイラー角を UI に出さないようキャッシュを捨てる
            _rotationCaches.Remove(model);
        }

        /// <summary>
        /// model に付いている子モデルを、ワールド位置を保ったまま配置ルートへ戻す。
        /// 親のラッパーを破棄すると子も一緒に破棄されるため、削除の前に呼ぶ。履歴には積まない
        /// </summary>
        private void DetachChildModels(StudioModelStatWrapper model)
        {
            var root = GetOrCreateParent().transform;
            foreach (var child in _models)
            {
                var state = GetAttachState(child);
                if (child == model || state == null || state.parentModelName != model.name)
                {
                    continue;
                }

                _attachStates.Remove(child);
                var childGo = child.obj as GameObject;
                if (childGo != null)
                {
                    ReparentKeepingWorld(child, childGo, root);
                    // ローカル値が変わるので履歴の基準を取り直す
                    // (取り直さないと、編集モード中は次のフレームで「移動」として履歴に積まれる)
                    history.Rebase(child);
                }
            }
        }

        /// <summary>
        /// ボーン名を直接指定してアタッチする。
        /// SceneEditor のタイムラインは AttachPoints に無いボーンも指定してくるため、
        /// 一覧に無い場合は臨時のアタッチポイントを作って委譲する
        /// （boneName が空なら解除）
        /// </summary>
        public void AttachByBoneName(StudioModelStatWrapper model, Maid maid, string boneName)
        {
            if (maid == null || string.IsNullOrEmpty(boneName))
            {
                Attach(model, null, null);
                return;
            }

            Attach(model, maid, FindOrCreateAttachPoint(boneName));
        }

        /// <summary>
        /// ボーン名に対応するアタッチポイントを返す。
        /// 定番一覧に無いボーンは表示名をボーン名で代用した臨時のポイントにする
        /// </summary>
        private static AttachPoint FindOrCreateAttachPoint(string boneName)
        {
            return AttachPoints.Find(p => p.boneName == boneName)
                ?? new AttachPoint { displayName = boneName, boneName = boneName };
        }

        /// <summary>
        /// タイムライン読込のような一括操作の最中か。
        /// 真の間は配置履歴の登録と、生成時の選択切り替えを行わない
        /// （読込のたびに Undo 履歴が大量に積まれるのを防ぐ）
        /// </summary>
        public bool isBatching { get; private set; }

        public void BeginBatch()
        {
            isBatching = true;
        }

        public void EndBatch()
        {
            isBatching = false;
        }

        /// <summary>
        /// 保存データのアタッチ状態を復元する。未アタッチならワールド配置へ戻す。
        /// アタッチ先モデルがまだ無いときは false (呼び出し側で親の復元後に再試行する)
        /// </summary>
        internal bool RestoreAttachState(StudioModelStatWrapper model, ModelPlacementPresetItem item)
        {
            if (!string.IsNullOrEmpty(item.attachModelName))
            {
                var parent = FindModelByName(item.attachModelName);
                if (parent == null)
                {
                    Attach(model, null, null);
                    return false;
                }
                if (!AttachToModel(model, parent, item.attachBoneName))
                {
                    // 循環するデータなど。ワールド配置に落として位置だけは入れ直せるようにする
                    Attach(model, null, null);
                }
                return true;
            }

            if (string.IsNullOrEmpty(item.attachMaidGuid) || string.IsNullOrEmpty(item.attachBoneName))
            {
                Attach(model, null, null);
                return true;
            }

            var maid = FindAttachTargetMaid(item.attachMaidGuid);
            // タイムライン経由のアタッチは定番一覧に無いボーンも使うため、
            // 一覧に無いボーン名は臨時のアタッチポイントとして復元する
            var point = FindOrCreateAttachPoint(item.attachBoneName);
            if (maid == null)
            {
                MTEUtils.LogWarning("アタッチ先が見つからないためワールド配置に戻します。{0}", item.attachBoneName);
                Attach(model, null, null);
                return true;
            }

            Attach(model, maid, point);
            return true;
        }

        /// <summary>
        /// guid からアタッチ先メイドを引く。別セーブのプリセットなど guid が一致しない場合は
        /// 現在の対象メイドで代替する（見つからなければ null）
        /// </summary>
        private static Maid FindAttachTargetMaid(string maidGuid)
        {
            var maid = GameMain.Instance.CharacterMgr.GetMaid(maidGuid);
            if (maid != null)
            {
                return maid;
            }

            var currentMaid = modItemManager.currentMaid;
            if (currentMaid != null)
            {
                MTEUtils.LogWarning("アタッチ先メイドが見つからないため現在の対象メイドに割り当てます。{0}", maidGuid);
            }

            return currentMaid;
        }

        /// <summary>
        /// 自前で配置したモデルかどうか
        /// </summary>
        public bool Owns(StudioModelStatWrapper model)
        {
            return model != null && model.pluginName == PluginName;
        }

        /// <summary>
        /// 配置モデルの表示状態を切り替える。自前配置分でなければ何もしない
        /// （MTE 側モデルの visible は MTE の管轄のため触らない）
        /// </summary>
        public void SetVisible(StudioModelStatWrapper model, bool visible)
        {
            if (!Owns(model))
            {
                return;
            }

            if (model.visible == visible)
            {
                return;
            }

            var historyState = history.TryCaptureState(model);

            model.visible = visible;

            var go = model.obj as GameObject;
            if (go != null)
            {
                go.SetActive(visible);
            }

            history.RegisterVisible(model, historyState, visible);
        }

        /// <summary>
        /// 配置したモデルを破棄する。自前配置分でなければ何もしない
        /// </summary>
        public void DeleteModel(StudioModelStatWrapper model)
        {
            if (!Owns(model))
            {
                return;
            }

            // 破棄すると状態を読めなくなるため、履歴用の控えは削除前に取る。
            // 一括操作中は履歴に積まないので控えも取らない
            var historyState = isBatching ? null : history.TryCaptureState(model);
            var historyName = model.displayName;

            // 破棄済みモデルを選択したままにはできないため、これは一括操作中でも解除する
            if (selectedModel == model)
            {
                selectedModel = null;
            }

            try
            {
                DetachChildModels(model);

                var go = model.obj as GameObject;
                if (go != null)
                {
                    ModelGizmoManager.instance.RemoveGizmo(go);
                    UnityEngine.Object.Destroy(go);
                }

                List<UnityEngine.Object> disposables;
                if (_disposables.TryGetValue(model, out disposables))
                {
                    DestroyAll(disposables);
                    _disposables.Remove(model);
                }
            }
            catch (Exception e)
            {
                MTEUtils.LogException(e);
            }

            _models.Remove(model);
            _modelContents.Remove(model);
            _attachStates.Remove(model);
            _rotationCaches.Remove(model);
            history.Forget(model);

            if (!isBatching)
            {
                history.RegisterDelete(historyState, historyName);
            }
        }

        /// <summary>
        /// 配置したモデルを全て破棄する。シーンをまたぐと参照が無効になるため遷移時に呼ぶ
        /// </summary>
        public void DeleteAll()
        {
            selectedModel = null;

            // 一括破棄は 1 体ずつ履歴に積んでも戻せないため登録しない。
            // 世代を進めて、既存の生成/削除エントリが復活させに来ないようにする
            history.RunSuppressed(() =>
            {
                foreach (var model in modelList)
                {
                    DeleteModel(model);
                }
            });
            history.InvalidateAll();

            _models.Clear();
            _modelContents.Clear();
            _disposables.Clear();
            _attachStates.Clear();
            _rotationCaches.Clear();

            if (_parentGo != null)
            {
                UnityEngine.Object.Destroy(_parentGo);
            }
            _parentGo = null;
        }

        private static string GetPresetPath(string name)
            => MTEUtils.CombinePaths(PluginUtils.ModelPresetDirPath, name + ".xml");

        /// <summary>ファイル名に使えない文字を除去する</summary>
        private static string SanitizePresetName(string name)
        {
            if (name == null)
            {
                return string.Empty;
            }

            foreach (var c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c.ToString(), "");
            }

            return name.Trim();
        }

        /// <summary>
        /// 保存済みプリセット名の一覧（拡張子なし・名前順）
        /// </summary>
        public List<string> GetPresetNames()
        {
            try
            {
                var names = new List<string>();
                foreach (var path in Directory.GetFiles(PluginUtils.ModelPresetDirPath, "*.xml"))
                {
                    names.Add(Path.GetFileNameWithoutExtension(path));
                }

                names.Sort();
                return names;
            }
            catch (Exception e)
            {
                MTEUtils.LogException(e);
                return new List<string>();
            }
        }

        /// <summary>
        /// 名前付きプリセットを削除する
        /// </summary>
        public void DeletePreset(string name)
        {
            try
            {
                var safeName = SanitizePresetName(name);
                if (safeName.Length == 0)
                {
                    return;
                }

                var path = GetPresetPath(safeName);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    MTEUtils.Log("配置プリセットを削除しました。{0}", safeName);
                }
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("配置プリセットの削除に失敗しました");
                MTEUtils.LogException(e);
            }
        }

        /// <summary>
        /// 自前配置分の配置内容を名前付きプリセットとして保存する
        /// </summary>
        public void SavePreset(string name)
        {
            var safeName = SanitizePresetName(name);
            if (safeName.Length == 0)
            {
                MTEUtils.LogWarning("プリセット名が空です");
                return;
            }

            var path = GetPresetPath(safeName);
            var tempPath = path + ".tmp";

            try
            {
                var preset = BuildPreset();

                // 書き込み途中の例外で既存ファイルを壊さないよう、一時ファイル経由で置き換える
                var serializer = new XmlSerializer(typeof(ModelPlacementPreset));
                // 理由は ConfigManager.SaveConfigXml と同じ（UTF-8 を明示する）
                using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(false)))
                {
                    serializer.Serialize(writer, preset);
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                File.Move(tempPath, path);

                MTEUtils.Log("配置プリセットを保存しました。{0} ({1}体)", safeName, preset.items.Count);
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("配置プリセットの保存に失敗しました");
                MTEUtils.LogException(e);

                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception e2)
                {
                    MTEUtils.LogException(e2);
                }
            }
        }

        /// <summary>
        /// 名前付きプリセットから配置を復元する。既存の自前配置分は置き換える
        /// </summary>
        public bool LoadPreset(string name)
        {
            try
            {
                var safeName = SanitizePresetName(name);
                var path = GetPresetPath(safeName);
                if (safeName.Length == 0 || !File.Exists(path))
                {
                    MTEUtils.LogWarning("配置プリセットがありません。{0}", path);
                    return false;
                }

                ModelPlacementPreset preset;
                var serializer = new XmlSerializer(typeof(ModelPlacementPreset));
                using (var stream = new FileStream(path, FileMode.Open))
                {
                    preset = (ModelPlacementPreset)serializer.Deserialize(stream);
                }

                var restored = ApplyPreset(preset);

                // 個別失敗はスキップされるため、実際に復元できた数を報告する
                MTEUtils.Log("配置プリセットを復元しました。{0} ({1}/{2}体)", safeName, restored, preset.items.Count);
                return true;
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("配置プリセットの復元に失敗しました");
                MTEUtils.LogException(e);
                return false;
            }
        }

        /// <summary>
        /// 現在の自前配置分の配置内容をプリセットデータとして取り出す
        /// </summary>
        private ModelPlacementPreset BuildPreset()
        {
            var preset = new ModelPlacementPreset();

            foreach (var model in _models)
            {
                var item = BuildPresetItem(model);
                if (item != null)
                {
                    preset.items.Add(item);
                }
            }

            return preset;
        }

        /// <summary>
        /// モデル1体分の状態を取り出す。破棄済みなら null。
        /// プリセット保存と操作履歴のスナップショットで同じ形式を使う
        /// </summary>
        internal ModelPlacementPresetItem BuildPresetItem(StudioModelStatWrapper model)
        {
            var go = model?.obj as GameObject;
            if (go == null)
            {
                return null;
            }

            var t = go.transform;
            var attach = GetAttachState(model);
            // 回転はキャッシュ値を保存し、UI に表示している数値と一致させる
            var euler = GetEulerAngles(model);
            var fileName = model.infoWrapper?.fileName;
            return new ModelPlacementPresetItem
            {
                fileName = fileName,
                type = ResolvePlacementType(fileName),
                myRoomId = ExtractMyRoomId(fileName),
                group = model.group,
                visible = model.visible,
                // UI・アタッチと揃えるためローカル系で保存する
                posX = t.localPosition.x, posY = t.localPosition.y, posZ = t.localPosition.z,
                rotX = euler.x, rotY = euler.y, rotZ = euler.z,
                sclX = t.localScale.x, sclY = t.localScale.y, sclZ = t.localScale.z,
                attachMaidGuid = attach?.maidGuid,
                attachBoneName = attach?.boneName,
                attachModelName = attach?.parentModelName,
                layer = go.layer,
            };
        }

        /// <summary>
        /// プリセットデータを現在のシーンに反映する。既存の自前配置分は置き換える。
        /// 個別失敗はスキップし、実際に復元できた数を返す
        /// </summary>
        internal int ApplyPreset(ModelPlacementPreset preset)
        {
            DeleteAll();

            // 旧形式はアタッチ先がスロット番号のため復元できない。黙って世界配置に落ちると気付けないので知らせる
            if (preset.version < ModelPlacementPreset.AttachGuidVersion)
            {
                MTEUtils.LogWarning(
                    "旧形式(version {0})の配置プリセットのため、アタッチ情報は復元されません", preset.version);
            }

            // プリセット復元は全体の入れ替えなので、1 体ずつは履歴に積まない
            var restored = 0;
            var pending = new List<KeyValuePair<StudioModelStatWrapper, ModelPlacementPresetItem>>();
            history.RunSuppressed(() =>
            {
                foreach (var item in preset.items)
                {
                    var model = RestoreModel(item);
                    if (model == null)
                    {
                        continue;
                    }
                    restored++;
                    if (!string.IsNullOrEmpty(item.attachModelName) && GetAttachState(model) == null)
                    {
                        pending.Add(new KeyValuePair<StudioModelStatWrapper, ModelPlacementPresetItem>(model, item));
                    }
                }

                // 親が後ろに並んでいた子は、全員の復元後に付け直す (付け替えは位置を戻すので Transform も入れ直す)
                foreach (var pair in pending)
                {
                    if (!RestoreAttachState(pair.Key, pair.Value))
                    {
                        MTEUtils.LogWarning("アタッチ先モデルが見つからないためワールド配置に戻します。{0}",
                            pair.Value.attachModelName);
                    }
                    ApplyTransform(pair.Key, pair.Value);
                }
            });

            // 復元直後はどれも選択していない状態にする
            selectedModel = null;

            return restored;
        }

        /// <summary>マイルームオブジェクトのファイル名接頭辞（"MYR_&lt;id&gt;" 形式）</summary>
        private const string MyRoomFileNamePrefix = "MYR_";

        /// <summary>MOD アイテムの menu 拡張子</summary>
        private const string MenuExtension = ".menu";

        /// <summary>
        /// ファイル名から生成種別を判定する。
        /// 保存・復元の双方がこの判定を通るので、種別の見分け方はここ 1 か所に閉じる
        /// </summary>
        internal static string ResolvePlacementType(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return ModelPlacementType.Mod;
            }
            if (IsBgObjectFileName(fileName))
            {
                return ModelPlacementType.Asset;
            }
            if (fileName.StartsWith(MyRoomFileNamePrefix, StringComparison.Ordinal))
            {
                return ModelPlacementType.MyRoom;
            }
            if (fileName.EndsWith(MenuExtension, StringComparison.OrdinalIgnoreCase))
            {
                return ModelPlacementType.Mod;
            }
            // 拡張子を持たないものは公式 BG プレハブ名として扱う
            return string.IsNullOrEmpty(Path.GetExtension(fileName))
                ? ModelPlacementType.Prefab
                : ModelPlacementType.Mod;
        }

        /// <summary>マイルームオブジェクトの配置ファイル名 ("MYR_&lt;id&gt;")</summary>
        internal static string GetMyRoomFileName(int myRoomId)
        {
            return MyRoomFileNamePrefix + myRoomId;
        }

        /// <summary>"MYR_&lt;id&gt;" 形式のファイル名から配置データ ID を取り出す。該当しなければ 0</summary>
        internal static int ExtractMyRoomId(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)
                || !fileName.StartsWith(MyRoomFileNamePrefix, StringComparison.Ordinal))
            {
                return 0;
            }
            int myRoomId;
            return int.TryParse(fileName.Substring(MyRoomFileNamePrefix.Length), out myRoomId)
                ? myRoomId
                : 0;
        }

        /// <summary>配置データのファイル名が背景オブジェクト (.asset_bg) を指すか</summary>
        internal static bool IsBgObjectFileName(string fileName)
        {
            return !string.IsNullOrEmpty(fileName)
                && fileName.EndsWith(
                    BgObjectAssetLoader.AssetBgExtension, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>"xxx.asset_bg" からアセットバンドル名 "xxx" を取り出す</summary>
        internal static string GetAssetBundleName(string fileName)
        {
            return Path.GetFileNameWithoutExtension(fileName);
        }

        /// <summary>
        /// 保存データからモデル1体を復元する。失敗時は null。
        /// プリセット復元と操作履歴の undo/redo で同じ経路を使う
        /// </summary>
        internal StudioModelStatWrapper RestoreModel(ModelPlacementPresetItem item)
        {
            // 保存時と同じ生成経路を再実行してから Transform を適用する。
            // type を持たない旧 XML は既定値 (Mod) で読まれるため、
            // 背景オブジェクトだけは従来どおり拡張子でも見分ける
            var type = item.type;
            if (type == ModelPlacementType.Mod && IsBgObjectFileName(item.fileName))
            {
                type = ModelPlacementType.Asset;
            }

            StudioModelStatWrapper wrapper;
            switch (type)
            {
                case ModelPlacementType.Asset:
                    wrapper = CreateBgObject(GetAssetBundleName(item.fileName), item.group, item.visible);
                    break;
                case ModelPlacementType.Prefab:
                    wrapper = CreateGameModel(item.fileName, item.group, item.visible);
                    break;
                case ModelPlacementType.MyRoom:
                    wrapper = CreateMyRoomObject(item.myRoomId, item.group, item.visible);
                    break;
                default:
                    wrapper = CreateModel(item.fileName, item.group, item.visible);
                    break;
            }
            if (wrapper?.obj as GameObject == null)
            {
                return null;
            }

            RestoreAttachState(wrapper, item);

            // Attach はローカル位置・回転をリセットするため、必ずアタッチの後に適用する
            ApplyTransform(wrapper, item);
            ApplyLayer(wrapper, item);
            return wrapper;
        }

        /// <summary>
        /// 保存データの位置・回転・拡縮をモデルへ適用する（アタッチ先は変更しない）
        /// </summary>
        internal void ApplyTransform(StudioModelStatWrapper model, ModelPlacementPresetItem item)
        {
            var go = model?.obj as GameObject;
            if (go == null)
            {
                return;
            }

            var t = go.transform;
            t.localPosition = new Vector3(item.posX, item.posY, item.posZ);
            // 回転はキャッシュ経由で適用し、保存した数値がそのまま UI に出るようにする
            SetEulerAngles(model, new Vector3(item.rotX, item.rotY, item.rotZ));
            t.localScale = new Vector3(item.sclX, item.sclY, item.sclZ);
        }

        /// <summary>
        /// 保存データのレイヤーをモデルへ適用する。
        /// レイヤーを持たない旧データは生成時の既定（設定値）のままにする
        /// </summary>
        private void ApplyLayer(StudioModelStatWrapper model, ModelPlacementPresetItem item)
        {
            var go = model?.obj as GameObject;
            // 未指定 (-1) のほか、外部連携 XML から壊れた番号が来た場合も既定のままにする
            if (go == null || !IsValidLayer(item.layer))
            {
                return;
            }

            SetModelLayer(model, go, item.layer);
        }

        /// <summary>
        /// ラッパーとモデルの中身のレイヤーを変える。ラッパー直下にアタッチされた別モデルは変えない
        /// </summary>
        private void SetModelLayer(StudioModelStatWrapper model, GameObject go, int layer)
        {
            go.layer = layer;
            GameObject content;
            if (_modelContents.TryGetValue(model, out content) && content != null)
            {
                SetLayerRecursively(content, layer);
            }
            else
            {
                SetLayerRecursively(go, layer);
            }
        }

        /// <summary>
        /// 現在の自前配置分の配置内容を XML 文字列として取得する（外部プラグイン連携用）。
        /// フォーマットは名前付きプリセットの xml と同一。失敗時は null
        /// </summary>
        public string GetPlacementXml()
        {
            try
            {
                var serializer = new XmlSerializer(typeof(ModelPlacementPreset));
                using (var writer = new StringWriter())
                {
                    serializer.Serialize(writer, BuildPreset());
                    return writer.ToString();
                }
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("配置内容のXML化に失敗しました");
                MTEUtils.LogException(e);
                return null;
            }
        }

        /// <summary>
        /// XML 文字列から配置を復元する（外部プラグイン連携用）。既存の自前配置分は置き換える
        /// </summary>
        public bool ApplyPlacementXml(string xml)
        {
            try
            {
                if (string.IsNullOrEmpty(xml))
                {
                    MTEUtils.LogWarning("配置XMLが空です");
                    return false;
                }

                ModelPlacementPreset preset;
                var serializer = new XmlSerializer(typeof(ModelPlacementPreset));
                using (var reader = new StringReader(xml))
                {
                    preset = (ModelPlacementPreset)serializer.Deserialize(reader);
                }

                var restored = ApplyPreset(preset);
                MTEUtils.Log("配置XMLを反映しました。({0}/{1}体)", restored, preset.items.Count);
                return true;
            }
            catch (Exception e)
            {
                MTEUtils.LogWarning("配置XMLの反映に失敗しました");
                MTEUtils.LogException(e);
                return false;
            }
        }

        /// <summary>
        /// menu のマテリアル変更・テクスチャ変更を適用し、生成したリソースを disposables に積む
        /// </summary>
        private static void ApplyMenuChanges(
            GameObject modelGo,
            ModelMenuScript script,
            List<UnityEngine.Object> disposables,
            bool strict = false)
        {
            if (script.materialChanges.Count == 0 && script.textureChanges.Count == 0)
            {
                return;
            }

            foreach (var smr in modelGo.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                // sharedMaterials を使う。materials は複製を作るので追跡対象とインスタンスがずれる
                var materials = smr.sharedMaterials;
                var nprApplied = false;
                var nprReflectionApplied = false;

                foreach (var change in script.materialChanges)
                {
                    if (change.materialNo < 0 || change.materialNo >= materials.Length)
                    {
                        if (strict) throw new InvalidOperationException("menuの材質番号がモデルの範囲外です。");
                        continue;
                    }

                    // LoadMaterial は欠損時に NDebug.Assert へ落ちるため、事前に存在を確かめる。
                    // MOD の mate は GameUty.FileSystem 側には無いので Mod 側も見る MTEUtils を使う
                    if (!MTEUtils.IsExistentFile(change.fileName))
                    {
                        if (strict) throw new InvalidOperationException("mateファイルが見つかりません。" + change.fileName);
                        MTEUtils.LogWarning("mateファイルが見つかりません。{0}", change.fileName);
                        continue;
                    }

                    // NPR 用の mate は ImportCM ではシェーダーを解決できないため NPRShader 側に投げる。
                    // NPRShader 未導入なら null が返るので通常ロードにフォールバックする
                    var material = NprShaderLoader.IsNprMaterial(change.fileName)
                        ? NprShaderLoader.LoadMaterial(change.fileName)
                        : null;
                    var nprLoaded = material != null;
                    if (material == null)
                    {
                        material = ImportCM.LoadMaterial(change.fileName, null);
                        if (material == null)
                        {
                            if (strict) throw new InvalidOperationException("材質を読み込めません。" + change.fileName);
                            continue;
                        }
                    }

                    materials[change.materialNo] = material;
                    disposables.Add(material);
                    nprApplied |= nprLoaded;
                    nprReflectionApplied |= nprLoaded && NprShaderLoader.IsReflectionMaterial(change.fileName);
                }

                foreach (var change in script.textureChanges)
                {
                    if (change.materialNo < 0 || change.materialNo >= materials.Length)
                    {
                        if (strict) throw new InvalidOperationException("menuのテクスチャ変更先がモデルの範囲外です。");
                        continue;
                    }

                    var material = materials[change.materialNo];
                    if (material == null || !material.HasProperty(change.propName))
                    {
                        if (strict) throw new InvalidOperationException("テクスチャの変更先プロパティがありません。" + change.propName);
                        continue;
                    }

                    // CreateTexture と違い TryCreateTexture は欠損時に null を返す（Assert に落ちない）
                    var texture = ImportCM.TryCreateTexture(change.fileName);
                    if (texture == null)
                    {
                        if (strict) throw new InvalidOperationException("texファイルを読み込めません。" + change.fileName);
                        MTEUtils.LogWarning("texファイルが読み込めません。{0}", change.fileName);
                        continue;
                    }

                    material.SetTexture(change.propName, texture);
                    disposables.Add(texture);
                }

                smr.sharedMaterials = materials;

                // NPR シェーダーは接線を前提に法線を作るため、NPRShader 側の配置オブジェクト処理と同じく再計算する
                if (nprApplied && smr.sharedMesh != null)
                {
                    smr.sharedMesh.RecalculateTangents();
                }

                // ModelMeshLoader は移植元に倣ってリフレクションプローブを切っているが、
                // _Reflection_ 系の NPR シェーダーはプローブが無いと反射が出ないので有効化する
                if (nprReflectionApplied)
                {
                    smr.reflectionProbeUsage = ReflectionProbeUsage.Simple;
                }
            }
        }

        private static void DestroyAll(List<UnityEngine.Object> disposables)
        {
            foreach (var obj in disposables)
            {
                if (obj != null)
                {
                    UnityEngine.Object.Destroy(obj);
                }
            }
            disposables.Clear();
        }

        /// <summary>
        /// 同一 menu 内で未使用の最小 group を返す。
        /// 呼び出し側（ModItemManager.CreateModel）は最初に一致したモデルで打ち切るため
        /// 3個目以降が既存の番号と衝突する。名前の一意性はツリーのキーに直結するのでここで採り直す
        /// </summary>
        private int ResolveGroup(string fileName, int hint)
        {
            var used = new HashSet<int>();
            foreach (var model in _models)
            {
                if (model.infoWrapper?.fileName == fileName)
                {
                    used.Add(model.group);
                }
            }

            if (!used.Contains(hint))
            {
                return hint;
            }

            // 0 の次は 2 から（"名前 (1)" は使わない既存の採番規則に合わせる）
            if (!used.Contains(0))
            {
                return 0;
            }
            for (int group = 2; ; group++)
            {
                if (!used.Contains(group))
                {
                    return group;
                }
            }
        }

        private static string GetModelName(string fileName, int group)
        {
            var baseName = Path.GetFileNameWithoutExtension(fileName);
            return group == 0 ? baseName : baseName + " (" + group + ")";
        }

        /// <summary>
        /// 新規配置モデルを載せるレイヤー。設定の既定値を使う。
        /// 配置後は SetLayerType でモデルごとに変えられる
        /// </summary>
        private static int GetModelLayer()
        {
            return ToLayer(config.defaultModelLayerType);
        }

        public static int ToLayer(ModelLayerType layerType)
        {
            if (layerType != ModelLayerType.Charactor)
            {
                return DefaultLayer;
            }

            var layer = LayerMask.NameToLayer(CharactorLayerName);
            return layer >= 0 ? layer : FallbackCharactorLayer;
        }

        /// <summary>Unity のレイヤー番号として有効か（0〜31 の 32 枚）</summary>
        private static bool IsValidLayer(int layer)
        {
            return layer >= 0 && layer <= MaxLayer;
        }

        /// <summary>Charactor 以外の番号はすべて Default 扱いにする</summary>
        public static ModelLayerType ToLayerType(int layer)
        {
            return layer == ToLayer(ModelLayerType.Charactor)
                ? ModelLayerType.Charactor
                : ModelLayerType.Default;
        }

        /// <summary>
        /// レイヤーは GameObject が持つ値を正とし、プラグイン側では別途保持しない
        /// </summary>
        public ModelLayerType GetLayerType(StudioModelStatWrapper model)
        {
            var go = model?.obj as GameObject;
            return go != null ? ToLayerType(go.layer) : config.defaultModelLayerType;
        }

        /// <summary>
        /// モデルのレイヤーを切り替える。自前配置分でなければ何もしない
        /// （MTE 側モデルのレイヤーは MTE の管轄のため触らない）
        /// </summary>
        public void SetLayerType(StudioModelStatWrapper model, ModelLayerType layerType)
        {
            if (!Owns(model))
            {
                return;
            }

            var go = model.obj as GameObject;
            if (go == null || ToLayerType(go.layer) == layerType)
            {
                return;
            }

            var historyState = isBatching ? null : history.TryCaptureState(model);

            SetModelLayer(model, go, ToLayer(layerType));

            if (!isBatching)
            {
                history.RegisterLayer(model, historyState, layerType);
            }
        }

        /// <summary>
        /// レイヤー番号を直接適用する。undo/redo で Default/Charactor 以外の番号
        /// （外部連携 XML 経由で載った値）もそのまま戻せるようにするための経路
        /// </summary>
        internal void SetLayer(StudioModelStatWrapper model, int layer)
        {
            var go = Owns(model) ? model.obj as GameObject : null;
            if (go == null || !IsValidLayer(layer))
            {
                return;
            }

            SetModelLayer(model, go, layer);
        }

        /// <summary>
        /// 配置初期位置を返す。カメラの注視点（CameraMain.GetTargetPos）の真下、床の高さに置く。
        /// 原点固定だと画面外に配置されて見えず、カメラ前方に置くと注視点からずれるため
        /// </summary>
        private static Vector3 GetDefaultPosition()
        {
            try
            {
                var pos = GameMain.Instance.MainCamera.GetTargetPos();
                pos.y = 0f;
                return pos;
            }
            catch (Exception e)
            {
                MTEUtils.LogException(e);
                return Vector3.zero;
            }
        }

        private GameObject GetOrCreateParent()
        {
            if (_parentGo == null)
            {
                _parentGo = new GameObject(ParentObjectName);
            }
            return _parentGo;
        }

        /// <summary>
        /// 操作ギズモを付ける。種別は dragType に従い排他。
        /// ゲーム本体の GizmoRender はメインカメラ前提で SceneView 上では操作できないため、
        /// カメラ非依存の TransformGizmo を ModelGizmoManager 経由で使う
        /// </summary>
        private void AddGizmo(GameObject target)
        {
            ModelGizmoManager.instance.AddGizmo(target);
        }

        /// <summary>
        /// 配置済み全モデルのギズモに現在の操作種別を反映
        /// </summary>
        private void ApplyDragType()
        {
            ModelGizmoManager.instance.SetToolAndVisible(
                ToGizmoTool(_dragType), _isModelEditMode && _dragType != GizmoDragType.None);
        }

        public static GizmoTool ToGizmoTool(GizmoDragType dragType)
        {
            switch (dragType)
            {
                case GizmoDragType.Move: return GizmoTool.Move;
                case GizmoDragType.Rotate: return GizmoTool.Rotate;
                case GizmoDragType.Scale: return GizmoTool.Scale;
                default: return GizmoTool.None;
            }
        }

        /// <summary>キー入力でギズモの操作種別を切り替える</summary>
        private void UpdateGizmoKeyInput()
        {
            if (!_isModelEditMode)
            {
                return;
            }

            if (config.GetKeyDown(KeyBindType.GizmoMove))
            {
                dragType = GizmoDragType.Move;
            }
            if (config.GetKeyDown(KeyBindType.GizmoRotate))
            {
                dragType = GizmoDragType.Rotate;
            }
            if (config.GetKeyDown(KeyBindType.GizmoScale))
            {
                dragType = GizmoDragType.Scale;
            }
        }

        // 前回同期時点の値。SceneEditor とどちら側が変更したかの判別に使う
        private GizmoDragType _lastSyncedDragType;
        private bool _lastSyncedUseLocalSpace;
        private GizmoTargetType _lastSyncedGizmoTargetType;
        private bool _gizmoToolSyncStarted;

        // ホスト型が未解決の間の再試行間隔 (フレーム)。
        // ホスト型の解決は毎フレーム行うほど安くはない (TryRegisterHostConnections と同じパターン)
        private const int GizmoToolSyncRetryIntervalFrames = 60;
        private int _lastGizmoToolSyncAttemptFrame = -GizmoToolSyncRetryIntervalFrames;

        /// <summary>
        /// ギズモ操作設定を SceneEditor (GizmoRenderer) と双方向同期する。
        /// SceneEditor 側にイベントが無いため毎フレームのポーリングで追従し、
        /// 前回同期値との差分でどちらが動いたかを判別する (同値なら no-op でループしない)。
        /// 両側が同フレームに変わった場合は MTE 側を優先する
        /// </summary>
        private void UpdateGizmoToolSync()
        {
            if (!_gizmoToolSyncStarted)
            {
                var frame = Time.frameCount;
                if (frame - _lastGizmoToolSyncAttemptFrame < GizmoToolSyncRetryIntervalFrames)
                {
                    return;
                }
                _lastGizmoToolSyncAttemptFrame = frame;
            }

            if (!GizmoToolClient.isAvailable)
            {
                return;
            }

            // 取得に失敗すると GizmoToolClient は無効へ倒れつつ既定値を返すため、
            // 読み出した後にもう一度確認する。既定値 (なし / Local) を SceneEditor の現在値と
            // 取り違えて MTE 側のギズモ設定を書き換えないようにする
            var hostTool = GizmoToolClient.tool;
            var hostUseLocalSpace = GizmoToolClient.useLocalSpace;
            if (!GizmoToolClient.isAvailable)
            {
                return;
            }

            if (!_gizmoToolSyncStarted)
            {
                // 初回は SceneEditor 側の現在値へ合わせる (SceneEditor を正とする)
                _gizmoToolSyncStarted = true;
                dragType = FromGizmoTool(hostTool);
                useLocalSpace = hostUseLocalSpace;
                _lastSyncedDragType = dragType;
                _lastSyncedUseLocalSpace = useLocalSpace;

                // 表示対象は旧版 SceneEditor に無いため、扱えるときだけ合わせる。
                // 扱えない間は MIE 自身の Config が正のまま
                if (GizmoToolClient.isTargetTypeAvailable)
                {
                    gizmoTargetType = GizmoToolClient.targetType;
                }
                _lastSyncedGizmoTargetType = gizmoTargetType;
                return;
            }

            if (dragType != _lastSyncedDragType)
            {
                GizmoToolClient.tool = ToGizmoTool(dragType);
            }
            else
            {
                dragType = FromGizmoTool(hostTool);
            }
            _lastSyncedDragType = dragType;

            if (useLocalSpace != _lastSyncedUseLocalSpace)
            {
                GizmoToolClient.useLocalSpace = useLocalSpace;
            }
            else
            {
                useLocalSpace = hostUseLocalSpace;
            }
            _lastSyncedUseLocalSpace = useLocalSpace;

            if (GizmoToolClient.isTargetTypeAvailable)
            {
                if (gizmoTargetType != _lastSyncedGizmoTargetType)
                {
                    GizmoToolClient.targetType = gizmoTargetType;
                }
                else
                {
                    gizmoTargetType = GizmoToolClient.targetType;
                }
                _lastSyncedGizmoTargetType = gizmoTargetType;
            }
        }

        public static GizmoDragType FromGizmoTool(GizmoTool tool)
        {
            switch (tool)
            {
                case GizmoTool.Move: return GizmoDragType.Move;
                case GizmoTool.Rotate: return GizmoDragType.Rotate;
                case GizmoTool.Scale: return GizmoDragType.Scale;
                default: return GizmoDragType.None;
            }
        }
    }
}
