using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ReisMawile.AnimationClipEditor
{
    /// <summary>
    /// 「Missing 修正」タブ（Missing の検知と修正）。
    /// 編集中のクリップ、または Animator Controller 内の全クリップを対象に、
    /// 見つからないパス／プロパティを一覧にし、付け替え先を指定してチェックした行をまとめて直す。
    /// </summary>
    public partial class AnimationClipEditorWindow
    {
        // ---- 入力 ----
        private int missingTargetMode; // 0: Animation Clip, 1: Animator Controller
        private AnimationClip missingClip;
        private RuntimeAnimatorController missingController;
        private string missingMessage = "";
        private bool keepBackup = true;
        private string backupFolder = "Assets/AnimationClipEditor/Backup";
        private string propertyCandidateFilter = "";

        // ---- 検知結果のキャッシュ ----
        // 対象の Clip 一覧と検知結果は、対象・Animator Root が変わったときと「再検査」のときだけ作り直す
        [NonSerialized] private List<MissingRow> cachedMissingRows;
        [NonSerialized] private List<AnimationClip> cachedMissingClips;
        [NonSerialized] private int cachedReadOnlyClipCount;
        [NonSerialized] private Object cachedMissingSource;
        [NonSerialized] private GameObject cachedMissingRoot;

        // ---- 行ごとの UI 状態（行キーごと。再検査しても残す） ----
        [NonSerialized] private Dictionary<string, GameObject> manualPathTargets = new Dictionary<string, GameObject>();
        [NonSerialized] private Dictionary<string, int> pathCandidateIndex = new Dictionary<string, int>();
        [NonSerialized] private Dictionary<string, string> chosenProperties = new Dictionary<string, string>();
        [NonSerialized] private HashSet<string> uncheckedMissingRows = new HashSet<string>();
        [NonSerialized] private HashSet<string> deleteMissingRows = new HashSet<string>(); // 処理を「削除」にした行

        private Vector2 missingScroll;
        [NonSerialized] private GUIStyle missingHeaderStyle;

        private class MissingCurve
        {
            public AnimationClip Clip;
            public EditorCurveBinding Binding;
        }

        private class MissingRow
        {
            public string Key;
            public MissingKind Kind;
            public string Path;
            public List<MissingCurve> Curves = new List<MissingCurve>();
            public List<AnimationClip> Clips = new List<AnimationClip>();
            public int ChildCurveCount; // Object のとき、子のパスにあるカーブの本数

            // パスの付け替え用（Object / Component）
            public List<string> CandidatePaths = new List<string>();
            public List<string> CandidateLabels = new List<string>();

            // プロパティ名の付け替え用（Property）
            public BindingCategory Category;
            public string BaseName;     // "blendShape.Foo" / "material._Foo"
            public string TypeLabel;
            public List<string> PropertyCandidates = new List<string>(); // 接頭辞なしの名前
            public string[] PopupOptions;  // Popup に出す選択肢（先頭は「未選択」）
            public string PopupOptionsKey; // PopupOptions を作ったときの絞り込み文字と選択中の名前
        }

        // ---------------- 検知（ClipEditor.cs の一覧からも使う） ----------------

        private MissingKind DetectMissing(EditorCurveBinding binding)
        {
            Transform t = string.IsNullOrEmpty(binding.path) ? animatorRoot.transform : animatorRoot.transform.Find(binding.path);
            if (t == null) return MissingKind.Object;
            if (binding.type == typeof(GameObject)) return MissingKind.None;
            if (binding.type == null || !typeof(Component).IsAssignableFrom(binding.type)) return MissingKind.None;

            Component component = t.GetComponent(binding.type);
            if (component == null) return MissingKind.Component;

            // 誤検知を避けるため、プロパティの有無は BlendShape と Material だけ確認する
            string prop = binding.propertyName;
            if (prop.StartsWith("blendShape.", StringComparison.Ordinal) && component is SkinnedMeshRenderer smr)
            {
                Mesh mesh = smr.sharedMesh;
                if (mesh == null || mesh.GetBlendShapeIndex(prop.Substring("blendShape.".Length)) < 0) return MissingKind.Property;
            }
            else if (prop.StartsWith("material.", StringComparison.Ordinal) && component is Renderer renderer)
            {
                if (!RendererHasMaterialProperty(renderer, prop.Substring("material.".Length))) return MissingKind.Property;
            }
            return MissingKind.None;
        }

        private static bool RendererHasMaterialProperty(Renderer renderer, string name)
        {
            name = ComponentSuffix.Replace(name, "");
            string textureName = name.EndsWith("_ST", StringComparison.Ordinal) ? name.Substring(0, name.Length - 3) : null;
            foreach (Material mat in renderer.sharedMaterials)
            {
                if (mat == null) continue;
                if (mat.HasProperty(name)) return true;
                if (textureName != null && mat.HasProperty(textureName)) return true;
            }
            return false;
        }

        private static string MissingLabel(MissingKind kind)
        {
            switch (kind)
            {
                case MissingKind.Object: return "オブジェクトなし";
                case MissingKind.Component: return "コンポーネントなし";
                case MissingKind.Property: return "プロパティなし";
                default: return "";
            }
        }

        // ---------------- 修正 UI ----------------

        private void DrawMissingFix()
        {
            EditorGUILayout.LabelField("Missing の検索・修正", EditorStyles.boldLabel);
            missingTargetMode = GUILayout.Toolbar(missingTargetMode, new[] { "Animation Clip", "Animator Controller" });
            if (missingTargetMode == 0)
            {
                missingClip = (AnimationClip)EditorGUILayout.ObjectField("Animation Clip", missingClip, typeof(AnimationClip), false);
            }
            else
            {
                missingController = (RuntimeAnimatorController)EditorGUILayout.ObjectField(
                    "Animator Controller", missingController, typeof(RuntimeAnimatorController), false);
            }

            if (animatorRoot == null)
            {
                EditorGUILayout.HelpBox("Animator Root を指定すると検査できます。", MessageType.None);
                return;
            }

            Object source = missingTargetMode == 0 ? (Object)missingClip : missingController;
            if (source == null)
            {
                EditorGUILayout.HelpBox(missingTargetMode == 0
                    ? "検査する Animation Clip を指定してください。"
                    : "Animator Controller を指定してください。", MessageType.None);
                return;
            }

            if (cachedMissingRows == null || source != cachedMissingSource || animatorRoot != cachedMissingRoot)
            {
                cachedMissingSource = source;
                cachedMissingRoot = animatorRoot;
                cachedMissingClips = GetMissingTargetClips(out cachedReadOnlyClipCount);
                DetectMissingRows(cachedMissingClips);
            }
            List<AnimationClip> clips = cachedMissingClips;

            if (cachedReadOnlyClipCount > 0)
            {
                EditorGUILayout.HelpBox(
                    $"編集できない Animation Clip（FBX 内・読み取り専用パッケージ内など）{cachedReadOnlyClipCount} 個は対象外です。", MessageType.Info);
            }
            if (clips.Count == 0)
            {
                EditorGUILayout.HelpBox("検査できる Animation Clip がありません。", MessageType.None);
                return;
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(
                    $"対象 {clips.Count} Clip / Missing {cachedMissingRows.Count} 項目", EditorStyles.miniLabel);
                if (GUILayout.Button("再検査", GUILayout.Width(80)))
                {
                    cachedMissingRows = null;
                    GUIUtility.ExitGUI();
                }
            }

            if (cachedMissingRows.Count == 0)
            {
                EditorGUILayout.HelpBox("Missing はありません。", MessageType.Info);
                return;
            }

            // バックアップ設定
            keepBackup = EditorGUILayout.ToggleLeft("バックアップを残す（書き換える Animation Clip を複製してから直す）", keepBackup);
            if (keepBackup)
            {
                backupFolder = EditorGUILayout.TextField("バックアップ先", backupFolder);
            }
            else
            {
                EditorGUILayout.HelpBox("バックアップなしで元の Animation Clip を直接書き換えます。", MessageType.Warning);
            }

            if (cachedMissingRows.Any(r => r.Kind == MissingKind.Property))
            {
                propertyCandidateFilter = EditorGUILayout.TextField(
                    new GUIContent("候補の絞り込み", "プロパティ名の付け替え先の候補を絞り込みます（全行共通）"), propertyCandidateFilter);
            }

            EnsureStyles();
            missingScroll = EditorGUILayout.BeginScrollView(missingScroll, GUILayout.Height(280));
            foreach (MissingRow row in cachedMissingRows)
            {
                if (row.Kind == MissingKind.Property) DrawPropertyRow(row);
                else DrawPathRow(row);
            }
            EditorGUILayout.EndScrollView();

            int checkedCount = cachedMissingRows.Count(IsRowChecked);
            using (new EditorGUI.DisabledScope(checkedCount == 0))
            {
                if (GUILayout.Button($"チェックした行をまとめて適用（{checkedCount} 行）", GUILayout.Height(30)))
                {
                    ApplyMissingFixes();
                    GUIUtility.ExitGUI();
                }
            }
        }

        // 検査対象の Clip を集める。書き換えられない Clip は除外し、その数を readOnlyCount に返す
        private List<AnimationClip> GetMissingTargetClips(out int readOnlyCount)
        {
            List<AnimationClip> clips;
            if (missingTargetMode == 0)
            {
                clips = missingClip != null ? new List<AnimationClip> { missingClip } : new List<AnimationClip>();
            }
            else
            {
                // animationClips は全レイヤー・サブステートマシン・BlendTree 内のクリップを含む
                clips = missingController != null
                    ? missingController.animationClips.Where(c => c != null).Distinct().ToList()
                    : new List<AnimationClip>();
            }

            List<AnimationClip> editable = clips.Where(c => GetReadOnlyReason(c) == null).ToList();
            readOnlyCount = clips.Count - editable.Count;
            return editable;
        }

        // 行の見出し（チェックボックス＋説明＋処理の選択）。
        // チェックできるのは、付け替え先が決まっている行か、処理を「削除」にした行だけ。戻り値は「削除」かどうか
        private bool DrawRowHeader(MissingRow row, string label)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                bool decided = HasFixTarget(row);
                bool isChecked = decided && !uncheckedMissingRows.Contains(row.Key);
                using (new EditorGUI.DisabledScope(!decided))
                {
                    bool now = EditorGUILayout.Toggle(isChecked, GUILayout.Width(16));
                    if (now != isChecked)
                    {
                        if (now) uncheckedMissingRows.Remove(row.Key);
                        else uncheckedMissingRows.Add(row.Key);
                    }
                }
                // 処理の選択は、ウィンドウを狭めても隠れないようチェックボックスのすぐ右に置く
                bool isDelete = deleteMissingRows.Contains(row.Key);
                int action = EditorGUILayout.Popup(isDelete ? 1 : 0, new[] { "付け替え", "削除" }, GUILayout.Width(70));
                if ((action == 1) != isDelete)
                {
                    if (action == 1) deleteMissingRows.Add(row.Key);
                    else deleteMissingRows.Remove(row.Key);
                    // 処理を選び直したらチェックを入れ直す
                    uncheckedMissingRows.Remove(row.Key);
                }

                // 見出しは折り返して表示し、横幅を押し広げないようにする
                if (missingHeaderStyle == null)
                {
                    missingHeaderStyle = new GUIStyle(missingLabelStyle) { wordWrap = true };
                }
                string tooltip = string.Join("\n", row.Clips.Take(30).Select(c => c.name)) +
                                 (row.Clips.Count > 30 ? $"\n…ほか {row.Clips.Count - 30} 件" : "");
                GUILayout.Label(new GUIContent(label, tooltip), missingHeaderStyle, GUILayout.MinWidth(0));
                return action == 1;
            }
        }

        private void DrawPathRow(MissingRow row)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                bool isDelete = DrawRowHeader(row,
                    $"{DisplayPath(row.Path)}   ※{MissingLabel(row.Kind)}   " +
                    $"{row.Clips.Count} Clip / {row.Curves.Count} カーブ");
                if (row.ChildCurveCount > 0)
                {
                    EditorGUILayout.LabelField(
                        $"子のパスのカーブ {row.ChildCurveCount} 本も一緒に{(isDelete ? "削除されます" : "直ります")}", EditorStyles.miniLabel);
                }
                if (isDelete)
                {
                    EditorGUILayout.LabelField($"→ この行のカーブ {row.Curves.Count} 本を削除します", EditorStyles.miniLabel);
                    return;
                }

                if (row.CandidatePaths.Count > 0)
                {
                    pathCandidateIndex.TryGetValue(row.Key, out int index);
                    index = Mathf.Clamp(index, 0, row.CandidatePaths.Count - 1);
                    pathCandidateIndex[row.Key] = EditorGUILayout.Popup("自動候補", index, row.CandidateLabels.ToArray());
                }
                else
                {
                    EditorGUILayout.LabelField("自動候補", "候補なし（同じ名前のオブジェクトがありません）");
                }

                manualPathTargets.TryGetValue(row.Key, out GameObject manual);
                var newManual = (GameObject)EditorGUILayout.ObjectField(
                    new GUIContent("手動指定", "指定すると自動候補より優先します"), manual, typeof(GameObject), true);
                if (newManual != manual)
                {
                    // 付け替え先を指定し直したらチェックを入れ直す
                    uncheckedMissingRows.Remove(row.Key);
                }
                manualPathTargets[row.Key] = newManual;
                if (manualPathTargets[row.Key] != null && !IsUnderRoot(manualPathTargets[row.Key]))
                {
                    EditorGUILayout.LabelField("※ Animator Root の子孫ではないため使えません", EditorStyles.miniLabel);
                }

                string fixPath = ResolvePathTarget(row);
                EditorGUILayout.LabelField("→ 付け替え先", fixPath != null ? DisplayPath(fixPath) : "未決定");
            }
        }

        private void DrawPropertyRow(MissingRow row)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                bool isDelete = DrawRowHeader(row,
                    $"{DisplayPath(row.Path)}  :  {row.BaseName}   [{row.TypeLabel}]   ※{MissingLabel(row.Kind)}   " +
                    $"{row.Clips.Count} Clip / {row.Curves.Count} カーブ");
                if (isDelete)
                {
                    EditorGUILayout.LabelField($"→ この行のカーブ {row.Curves.Count} 本を削除します", EditorStyles.miniLabel);
                    return;
                }

                if (row.PropertyCandidates.Count == 0)
                {
                    EditorGUILayout.LabelField("付け替え先", "候補なし");
                    return;
                }

                chosenProperties.TryGetValue(row.Key, out string chosen);
                string[] options = GetPropertyPopupOptions(row, chosen);
                int index = string.IsNullOrEmpty(chosen) ? 0 : Array.IndexOf(options, chosen);
                int newIndex = EditorGUILayout.Popup("付け替え先", index, options);
                if (newIndex != index)
                {
                    chosenProperties[row.Key] = newIndex <= 0 ? null : options[newIndex];
                    // 付け替え先を選び直したらチェックを入れ直す
                    uncheckedMissingRows.Remove(row.Key);
                }
            }
        }

        // 絞り込み文字か選択中の名前が変わったときだけ選択肢を作り直す
        private string[] GetPropertyPopupOptions(MissingRow row, string chosen)
        {
            string key = propertyCandidateFilter + "\n" + chosen;
            if (row.PopupOptions != null && row.PopupOptionsKey == key) return row.PopupOptions;

            List<string> options = string.IsNullOrEmpty(propertyCandidateFilter)
                ? new List<string>(row.PropertyCandidates)
                : row.PropertyCandidates
                    .Where(n => n.IndexOf(propertyCandidateFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
            // 絞り込みで消えても、選択中の名前は表示に残す
            if (!string.IsNullOrEmpty(chosen) && !options.Contains(chosen)) options.Insert(0, chosen);
            options.Insert(0, "（未選択）");

            row.PopupOptions = options.ToArray();
            row.PopupOptionsKey = key;
            return row.PopupOptions;
        }

        // ---------------- 検知結果の作成 ----------------

        private void DetectMissingRows(List<AnimationClip> clips)
        {
            cachedMissingRows = new List<MissingRow>();
            var missing = new List<(MissingCurve curve, MissingKind kind)>();
            foreach (AnimationClip clip in clips)
            {
                foreach (EditorCurveBinding binding in GetAllBindings(clip))
                {
                    MissingKind kind = DetectMissing(binding);
                    if (kind != MissingKind.None)
                    {
                        missing.Add((new MissingCurve { Clip = clip, Binding = binding }, kind));
                    }
                }
            }
            if (missing.Count == 0) return;

            Transform[] allTransforms = animatorRoot.GetComponentsInChildren<Transform>(true);

            // オブジェクトなし：親のパスも見つからないものは、いちばん上のパスの行にまとめる
            var objectPaths = new HashSet<string>(missing.Where(m => m.kind == MissingKind.Object).Select(m => m.curve.Binding.path));
            foreach (string path in objectPaths.Where(p => !HasAncestorIn(p, objectPaths)).OrderBy(p => p, StringComparer.Ordinal))
            {
                var row = new MissingRow { Key = "o:" + path, Kind = MissingKind.Object, Path = path };
                row.Curves = missing
                    .Where(m => m.kind == MissingKind.Object && IsSameOrChildPath(m.curve.Binding.path, path))
                    .Select(m => m.curve).ToList();
                row.ChildCurveCount = row.Curves.Count(c => c.Binding.path != path);
                FillPathCandidates(row, allTransforms);
                cachedMissingRows.Add(row);
            }

            // コンポーネントなし：パスごとに 1 行
            foreach (var group in missing.Where(m => m.kind == MissingKind.Component).GroupBy(m => m.curve.Binding.path))
            {
                var row = new MissingRow { Key = "c:" + group.Key, Kind = MissingKind.Component, Path = group.Key };
                row.Curves = group.Select(m => m.curve).ToList();
                FillPathCandidates(row, allTransforms);
                cachedMissingRows.Add(row);
            }

            // プロパティなし：パス＋型＋成分を除いた名前ごとに 1 行
            foreach (var group in missing.Where(m => m.kind == MissingKind.Property)
                         .GroupBy(m => $"{m.curve.Binding.path}|{m.curve.Binding.type?.FullName}|{CreateEntry(m.curve.Binding).BaseName}"))
            {
                MissingCurve first = group.First().curve;
                BindingEntry entry = CreateEntry(first.Binding);
                var row = new MissingRow
                {
                    Key = "p:" + group.Key,
                    Kind = MissingKind.Property,
                    Path = first.Binding.path,
                    Category = entry.Category,
                    BaseName = entry.BaseName,
                    TypeLabel = entry.Category == BindingCategory.Material ? "Material" : first.Binding.type?.Name,
                };
                row.Curves = group.Select(m => m.curve).ToList();
                FillPropertyCandidates(row);
                cachedMissingRows.Add(row);
            }

            foreach (MissingRow row in cachedMissingRows)
            {
                row.Clips = row.Curves.Select(c => c.Clip).Distinct().ToList();
            }
        }

        // 同じ名前のオブジェクトを候補にする。必要なコンポーネントを全部持つものを先頭に
        private void FillPathCandidates(MissingRow row, Transform[] allTransforms)
        {
            string name = row.Path.Substring(row.Path.LastIndexOf('/') + 1);
            List<Type> requiredTypes = row.Curves
                .Select(c => c.Binding.type)
                .Where(t => t != null && t != typeof(GameObject) && t != typeof(Transform) && typeof(Component).IsAssignableFrom(t))
                .Distinct().ToList();

            var candidates = allTransforms
                .Where(t => t.name == name)
                .Select(t => new
                {
                    Path = GetRelativePath(t),
                    HasAll = requiredTypes.All(type => t.GetComponent(type) != null),
                })
                .Where(c => c.Path != row.Path)
                .OrderByDescending(c => c.HasAll)
                .ThenBy(c => c.Path, StringComparer.Ordinal)
                .ToList();

            row.CandidatePaths = candidates.Select(c => c.Path).ToList();
            // Popup はスラッシュを階層メニューにするので全角に置き換えて表示する
            row.CandidateLabels = candidates
                .Select(c => DisplayPath(c.Path).Replace("/", "／") + (c.HasAll ? "" : "   （コンポーネント不足）"))
                .ToList();
        }

        // 付け替え先の候補（そのオブジェクトに実在する BlendShape / マテリアルプロパティ）
        private void FillPropertyCandidates(MissingRow row)
        {
            Transform t = string.IsNullOrEmpty(row.Path) ? animatorRoot.transform : animatorRoot.transform.Find(row.Path);
            Type type = row.Curves[0].Binding.type;
            Component component = t != null && type != null ? t.GetComponent(type) : null;
            var names = new List<string>();

            if (row.Category == BindingCategory.BlendShape && component is SkinnedMeshRenderer smr && smr.sharedMesh != null)
            {
                Mesh mesh = smr.sharedMesh;
                for (int i = 0; i < mesh.blendShapeCount; i++) names.Add(mesh.GetBlendShapeName(i));
            }
            else if (row.Category == BindingCategory.Material && component is Renderer renderer)
            {
                // 成分付き（.r / .x など）なら Color・Vector、成分なしなら数値型だけを候補にする
                bool isVector = row.Curves.Any(c => ComponentSuffix.IsMatch(c.Binding.propertyName));
                foreach (Material mat in renderer.sharedMaterials)
                {
                    if (mat == null || mat.shader == null) continue;
                    Shader shader = mat.shader;
                    for (int i = 0; i < shader.GetPropertyCount(); i++)
                    {
                        ShaderPropertyType propType = shader.GetPropertyType(i);
                        bool vectorType = propType == ShaderPropertyType.Color || propType == ShaderPropertyType.Vector;
                        if (propType == ShaderPropertyType.Texture || vectorType != isVector) continue;
                        names.Add(shader.GetPropertyName(i));
                    }
                }
            }

            row.PropertyCandidates = names.Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            // 初期選択：同じ名前（大文字小文字無視）→ 名前を含むもの → 未選択
            if (!chosenProperties.ContainsKey(row.Key))
            {
                string oldName = StripPropertyPrefix(row.BaseName);
                string match = row.PropertyCandidates.FirstOrDefault(n => string.Equals(n, oldName, StringComparison.OrdinalIgnoreCase))
                               ?? row.PropertyCandidates.FirstOrDefault(n =>
                                   n.IndexOf(oldName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   oldName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0);
                chosenProperties[row.Key] = match;
            }
        }

        // ---------------- 適用 ----------------

        private void ApplyMissingFixes()
        {
            List<MissingRow> rows = cachedMissingRows.Where(IsRowChecked).ToList();
            if (rows.Count == 0) return;

            if (!keepBackup &&
                !EditorUtility.DisplayDialog("確認", "バックアップなしで元の Animation Clip を直接書き換えます。よろしいですか？", "書き換える", "キャンセル"))
            {
                return;
            }

            List<AnimationClip> clips = rows.SelectMany(r => r.Clips).Distinct().ToList();

            string backupPath = null;
            if (keepBackup)
            {
                if (!backupFolder.Replace('\\', '/').StartsWith("Assets", StringComparison.Ordinal))
                {
                    EditorUtility.DisplayDialog("エラー", "バックアップ先は Assets から始まるパスにしてください。", "OK");
                    return;
                }
                backupPath = BackupClips(clips);
            }

            Undo.RecordObjects(clips.Cast<Object>().ToArray(), "Fix Missing Curves");
            int moved = 0;
            int skipped = 0;

            // パスの付け替え（親から順に）→ プロパティ名の付け替え
            List<MissingRow> deleteRows = rows.Where(r => deleteMissingRows.Contains(r.Key)).ToList();
            List<MissingRow> fixRows = rows.Except(deleteRows).ToList();
            int deleted = 0;

            foreach (MissingRow row in fixRows.Where(r => r.Kind != MissingKind.Property).OrderBy(r => r.Path.Length))
            {
                string newPath = ResolvePathTarget(row);
                foreach (AnimationClip clip in row.Clips)
                {
                    IEnumerable<EditorCurveBinding> bindings = row.Kind == MissingKind.Object
                        // 子のパスもまとめて付け替えるので、その時点のクリップから取り直す
                        ? GetAllBindings(clip).Where(b => IsSameOrChildPath(b.path, row.Path)).ToList()
                        : row.Curves.Where(c => c.Clip == clip).Select(c => c.Binding).ToList();
                    foreach (EditorCurveBinding binding in bindings)
                    {
                        string rest = binding.path.Substring(row.Path.Length);
                        if (newPath.Length == 0) rest = rest.TrimStart('/');
                        EditorCurveBinding newBinding = binding;
                        newBinding.path = newPath + rest;
                        if (MoveCurve(clip, binding, newBinding)) moved++;
                        else skipped++;
                    }
                }
            }

            foreach (MissingRow row in fixRows.Where(r => r.Kind == MissingKind.Property))
            {
                string prefix = row.Category == BindingCategory.Material ? "material." : "blendShape.";
                string newName = chosenProperties[row.Key];
                foreach (MissingCurve curve in row.Curves)
                {
                    string suffix = "";
                    if (row.Category == BindingCategory.Material)
                    {
                        Match match = ComponentSuffix.Match(curve.Binding.propertyName);
                        if (match.Success) suffix = match.Value;
                    }
                    EditorCurveBinding newBinding = curve.Binding;
                    newBinding.propertyName = prefix + newName + suffix;
                    if (MoveCurve(curve.Clip, curve.Binding, newBinding)) moved++;
                    else skipped++;
                }
            }

            // 削除（付け替えの後に行う）
            foreach (MissingRow row in deleteRows)
            {
                foreach (AnimationClip clip in row.Clips)
                {
                    IEnumerable<EditorCurveBinding> bindings = row.Kind == MissingKind.Object
                        ? GetAllBindings(clip).Where(b => IsSameOrChildPath(b.path, row.Path)).ToList()
                        : row.Curves.Where(c => c.Clip == clip).Select(c => c.Binding).ToList();
                    foreach (EditorCurveBinding binding in bindings)
                    {
                        if (binding.isPPtrCurve) AnimationUtility.SetObjectReferenceCurve(clip, binding, null);
                        else AnimationUtility.SetEditorCurve(clip, binding, null);
                        deleted++;
                    }
                }
            }

            foreach (AnimationClip clip in clips)
            {
                EditorUtility.SetDirty(clip);
                AssetDatabase.SaveAssetIfDirty(clip);
            }

            cachedMissingRows = null;
            cachedClipBindings = null;
            missingMessage = $"Missing を修正しました：{rows.Count} 行 / 付け替え {moved} 本・削除 {deleted} 本（{clips.Count} Clip）。Ctrl+Z でまとめて戻せます。" +
                          (skipped > 0 ? $"\n付け替え先に同じカーブが既にあったため {skipped} 本はそのままにしています。" : "") +
                          (backupPath != null ? $"\nバックアップ：{backupPath}" : "\nバックアップは作成していません。");
        }

        // カーブを新しいバインディングへ移す。移動先に既にある場合や同じ場所なら何もしない
        private static bool MoveCurve(AnimationClip clip, EditorCurveBinding from, EditorCurveBinding to)
        {
            if (from.path == to.path && from.propertyName == to.propertyName && from.type == to.type) return false;

            if (from.isPPtrCurve)
            {
                if (AnimationUtility.GetObjectReferenceCurve(clip, to) != null) return false;
                ObjectReferenceKeyframe[] keys = AnimationUtility.GetObjectReferenceCurve(clip, from);
                if (keys == null) return false;
                AnimationUtility.SetObjectReferenceCurve(clip, to, keys);
                AnimationUtility.SetObjectReferenceCurve(clip, from, null);
            }
            else
            {
                if (AnimationUtility.GetEditorCurve(clip, to) != null) return false;
                AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, from);
                if (curve == null) return false;
                AnimationUtility.SetEditorCurve(clip, to, curve);
                AnimationUtility.SetEditorCurve(clip, from, null);
            }
            return true;
        }

        // 書き換えるクリップだけを バックアップ先/日時/ に複製する
        private string BackupClips(List<AnimationClip> clips)
        {
            string folder = $"{backupFolder.Replace('\\', '/').TrimEnd('/')}/{DateTime.Now:yyyyMMdd_HHmmss}";
            EnsureFolder(folder);
            foreach (AnimationClip clip in clips)
            {
                // Controller に埋め込まれたクリップでも複製できるよう Instantiate で作る
                AnimationClip copy = Instantiate(clip);
                copy.name = clip.name;
                string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{SanitizeFileName(clip.name)}.anim");
                AssetDatabase.CreateAsset(copy, path);
            }
            AssetDatabase.SaveAssets();
            return folder;
        }

        // ---------------- 補助 ----------------

        private bool IsRowChecked(MissingRow row)
        {
            return HasFixTarget(row) && !uncheckedMissingRows.Contains(row.Key);
        }

        private bool HasFixTarget(MissingRow row)
        {
            if (deleteMissingRows.Contains(row.Key)) return true;
            if (row.Kind == MissingKind.Property)
            {
                return chosenProperties.TryGetValue(row.Key, out string chosen) && !string.IsNullOrEmpty(chosen);
            }
            return ResolvePathTarget(row) != null;
        }

        // 手動指定 → 自動候補 の順で付け替え先のパスを決める（決まらなければ null）
        private string ResolvePathTarget(MissingRow row)
        {
            if (manualPathTargets.TryGetValue(row.Key, out GameObject manual) && manual != null && IsUnderRoot(manual))
            {
                return GetRelativePath(manual.transform);
            }
            if (row.CandidatePaths.Count == 0) return null;
            pathCandidateIndex.TryGetValue(row.Key, out int index);
            return row.CandidatePaths[Mathf.Clamp(index, 0, row.CandidatePaths.Count - 1)];
        }

        private bool IsUnderRoot(GameObject go)
        {
            return go == animatorRoot || go.transform.IsChildOf(animatorRoot.transform);
        }

        private static IEnumerable<EditorCurveBinding> GetAllBindings(AnimationClip clip)
        {
            return AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip));
        }

        private static bool IsSameOrChildPath(string path, string parent)
        {
            if (parent.Length == 0) return true;
            return path == parent || path.StartsWith(parent + "/", StringComparison.Ordinal);
        }

        // パスの親のどれかが set に含まれるか
        private static bool HasAncestorIn(string path, HashSet<string> set)
        {
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                if (set.Contains(path.Substring(0, i))) return true;
            }
            return false;
        }

        private static string StripPropertyPrefix(string name)
        {
            if (name.StartsWith("material.", StringComparison.Ordinal)) return name.Substring("material.".Length);
            if (name.StartsWith("blendShape.", StringComparison.Ordinal)) return name.Substring("blendShape.".Length);
            return name;
        }
    }
}
