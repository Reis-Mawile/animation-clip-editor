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
    /// パラメータ検索（Clip 生成・Clip 編集の両タブ共通）と「Clip 編集」タブ。
    /// 検索の範囲の配下にあるアニメーション可能なパラメータ（Material 以外も含む）を検索し、
    /// まとめて／個別に選択する。編集モードでは既存 AnimationClip へのパラメータ追加・削除を行う。
    /// </summary>
    public partial class AnimationClipEditorWindow
    {
        private enum BindingCategory
        {
            All,
            Material,
            BlendShape,
            GameObject,
            Transform,
            Other,
        }

        // ---- 検索・編集用の入力 ----
        private AnimationClip editClip;
        private BindingCategory categoryFilter = BindingCategory.All;
        private string bindingSearchText = "";
        // 選択はカーブ単位（BindingEntry.Id）で持つので、まとめ選択と個別選択を混ぜられる
        [NonSerialized] private HashSet<string> selectedBindingIds = new HashSet<string>();
        // 開いている行（検索は "st:" 種類 / "s:" プロパティ、Clip 一覧は "ct:" 種類 / "c:" プロパティ + キー）
        [NonSerialized] private HashSet<string> expandedGroupKeys = new HashSet<string>();

        // ---- 検索候補のキャッシュ（検索の範囲の配下の全バインディング） ----
        [NonSerialized] private List<BindingEntry> cachedBindings;
        [NonSerialized] private GameObject cachedSearchRoot;
        [NonSerialized] private GameObject cachedBindingRoot;
        [NonSerialized] private bool cachedBindingIncludeInactive;
        [NonSerialized] private List<BindingTypeGroup> cachedSearchGroups;
        [NonSerialized] private string cachedSearchKey;

        // ---- クリップ内容のキャッシュ ----
        [NonSerialized] private List<BindingEntry> cachedClipBindings;
        [NonSerialized] private HashSet<string> cachedClipBindingIds;
        [NonSerialized] private List<BindingTypeGroup> cachedClipGroups;
        [NonSerialized] private int cachedClipMissingCount;
        [NonSerialized] private string cachedClipReadOnlyReason; // null なら編集できる
        [NonSerialized] private AnimationClip cachedClip;
        [NonSerialized] private GameObject cachedClipRoot;

        // ---- 表示用 ----
        private Vector2 searchScroll;
        private Vector2 clipScroll;
        private string editMessage = "";
        [NonSerialized] private GUIStyle missingLabelStyle;
        [NonSerialized] private GUIStyle rowButtonStyle;
        [NonSerialized] private GUIStyle typeHeaderStyle;
        [NonSerialized] private GUIStyle typeHeaderMissingStyle;
        [NonSerialized] private GUIStyle typeRowStyle; // 種類の段の行（背景色と上下の余白）
        [NonSerialized] private Texture2D typeRowBackground;

        // 一度に描画する行数の上限（多すぎると GUI が重くなるため）
        private const int MaxSearchRows = 300;
        private const float ChildIndent = 24f;
        // 一度にこれより多いカーブを削除するときは確認する
        private const int BulkConfirmThreshold = 100;

        // Color / Vector / Transform などの成分接尾辞
        private static readonly Regex ComponentSuffix = new Regex(@"\.(x|y|z|w|r|g|b|a)$");

        // クリップのカーブが Animator Root 配下で何を見つけられないか
        private enum MissingKind
        {
            None,
            Object,    // パスのオブジェクトが無い
            Component, // オブジェクトはあるがコンポーネントが無い
            Property,  // コンポーネントはあるが BlendShape / マテリアルのプロパティが無い
        }

        private class BindingEntry
        {
            public EditorCurveBinding Binding;
            public string Id;
            public BindingCategory Category;
            public string BaseName; // 成分接尾辞を除いたプロパティ名
            public MissingKind Missing; // Animator Root から見たときの欠落の種類（クリップ内のみで使用）
        }

        // 同じプロパティを全オブジェクト分まとめたもの（プロパティの段）。Entries が場所の段になる
        private class BindingGroup
        {
            public string Key;
            public string BaseName;
            public string Label;
            public string TypeKey;   // 種類の段のキー
            public string TypeLabel; // 種類の段の表示名（Material / BlendShape / 型名）
            public List<BindingEntry> Entries = new List<BindingEntry>();
        }

        // 同じ種類（コンポーネントの型など）のプロパティをまとめたもの（種類の段）
        private class BindingTypeGroup
        {
            public string Key;
            public string Label;
            public int SortOrder;
            public List<BindingGroup> Groups = new List<BindingGroup>();
            public List<BindingEntry> AllEntries = new List<BindingEntry>();
        }

        private void OnEnable()
        {
            Undo.undoRedoPerformed += OnUndoRedo;
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= OnUndoRedo;
            // 背景色用のテクスチャは自動では消えないので、閉じるとき・再読み込み時に破棄する
            if (typeRowBackground != null)
            {
                DestroyImmediate(typeRowBackground);
                typeRowBackground = null;
            }
            typeRowStyle = null;
        }

        private void OnUndoRedo()
        {
            cachedClipBindings = null;
            cachedMissingRows = null;
            Repaint();
        }

        private void EnsureStyles()
        {
            if (missingLabelStyle == null)
            {
                missingLabelStyle = new GUIStyle(EditorStyles.label);
                missingLabelStyle.normal.textColor = new Color(1f, 0.45f, 0.3f);
            }
            if (rowButtonStyle == null)
            {
                rowButtonStyle = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft };
            }
            if (typeHeaderStyle == null)
            {
                // 種類の段の見出し。折り返して横幅を押し広げないようにする
                typeHeaderStyle = new GUIStyle(EditorStyles.boldLabel) { wordWrap = true };
                typeHeaderMissingStyle = new GUIStyle(typeHeaderStyle);
                typeHeaderMissingStyle.normal.textColor = missingLabelStyle.normal.textColor;
            }
            if (typeRowStyle == null || typeRowBackground == null)
            {
                // 種類の段を見分けやすくするため、薄い背景色と上下の余白を付ける
                typeRowBackground = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                typeRowBackground.SetPixel(0, 0, EditorGUIUtility.isProSkin
                    ? new Color(1f, 1f, 1f, 0.08f)
                    : new Color(0f, 0f, 0f, 0.10f));
                typeRowBackground.Apply();
                typeRowStyle = new GUIStyle
                {
                    padding = new RectOffset(2, 2, 4, 4),
                    margin = new RectOffset(0, 0, 3, 1),
                };
                typeRowStyle.normal.background = typeRowBackground;
            }
        }

        private void DrawClipEditor(string rootError)
        {
            EditorGUILayout.LabelField("Animation Clip", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                editClip = (AnimationClip)EditorGUILayout.ObjectField("編集する Animation Clip", editClip, typeof(AnimationClip), false);
                if (GUILayout.Button("新規", GUILayout.Width(50)))
                {
                    CreateNewClip();
                }
            }

            EditorGUILayout.Space();
            DrawClipBindingList();

            EditorGUILayout.Space();
            DrawBindingSearch(rootError);

            using (new EditorGUI.DisabledScope(!IsEditClipEditable() || selectedBindingIds.Count == 0))
            {
                if (GUILayout.Button("選択したパラメータを Animation Clip に追加", GUILayout.Height(30)))
                {
                    AddSelectedBindingsToClip();
                }
            }

            if (!string.IsNullOrEmpty(editMessage))
            {
                EditorGUILayout.HelpBox(editMessage, MessageType.Info);
            }
        }

        // 出力フォルダを初期位置にして空のクリップを作る
        private void CreateNewClip()
        {
            string folder = outputFolder.Replace('\\', '/').TrimEnd('/');
            if (!AssetDatabase.IsValidFolder(folder)) folder = "Assets";
            string path = EditorUtility.SaveFilePanelInProject("新規 Animation Clip", "NewClip", "anim", "保存先を選んでください", folder);
            if (!string.IsNullOrEmpty(path))
            {
                if (AssetDatabase.LoadAssetAtPath<Object>(path) != null)
                {
                    // CreateAsset で上書きすると GUID が変わり参照が切れるため、既存ファイルは開くだけにする
                    EditorUtility.DisplayDialog("確認", "同名のファイルが既にあるため、そのファイルを開きます。\n" + path, "OK");
                    editClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                }
                else
                {
                    var clip = new AnimationClip();
                    AssetDatabase.CreateAsset(clip, path);
                    AssetDatabase.SaveAssets();
                    editClip = clip;
                }
            }
            GUIUtility.ExitGUI();
        }

        // ---------------- クリップ内のパラメータ一覧 ----------------

        private void DrawClipBindingList()
        {
            EditorGUILayout.LabelField("Animation Clip 内のパラメータ", EditorStyles.boldLabel);
            if (editClip == null)
            {
                EditorGUILayout.HelpBox("編集する Animation Clip を指定するか、「新規」で作成してください。", MessageType.None);
                return;
            }

            if (cachedClipBindings == null || editClip != cachedClip || animatorRoot != cachedClipRoot)
            {
                RefreshClipBindings();
            }

            if (cachedClipReadOnlyReason != null)
            {
                EditorGUILayout.HelpBox($"この Animation Clip は編集できません（{cachedClipReadOnlyReason}）。追加・削除はできません。", MessageType.Warning);
            }

            List<BindingTypeGroup> typeGroups = cachedClipGroups;
            EditorGUILayout.LabelField(
                $"{typeGroups.Count} 種類 / {typeGroups.Sum(t => t.Groups.Count)} プロパティ（カーブ {cachedClipBindings.Count} 本）" +
                (cachedClipMissingCount > 0 ? $"　※Animator Root から見つからないもの {cachedClipMissingCount} 本" : ""),
                EditorStyles.miniLabel);
            if (typeGroups.Count == 0) return;
            bool editable = cachedClipReadOnlyReason == null;

            EnsureStyles();
            List<BindingEntry> removeTarget = null;
            clipScroll = EditorGUILayout.BeginScrollView(clipScroll, GUILayout.Height(200));
            foreach (BindingTypeGroup typeGroup in typeGroups)
            {
                // 種類の段：見出しを押すと開閉、「削除」でその種類をまとめて削除
                int typeMissing = typeGroup.AllEntries.Count(e => e.Missing != MissingKind.None);
                string typeKey = "ct:" + typeGroup.Key;
                bool typeExpanded;
                using (new EditorGUILayout.HorizontalScope(typeRowStyle))
                {
                    typeExpanded = DrawExpandToggle(typeKey);
                    string typeLabel = $"[{typeGroup.Label}]   {typeGroup.Groups.Count} プロパティ / {typeGroup.AllEntries.Count} カーブ" +
                                       (typeMissing > 0 ? $"   ※見つからない {typeMissing}" : "");
                    if (GUILayout.Button(typeLabel, typeMissing > 0 ? typeHeaderMissingStyle : typeHeaderStyle, GUILayout.MinWidth(50)))
                    {
                        ToggleExpanded(typeKey);
                        typeExpanded = !typeExpanded;
                    }
                    using (new EditorGUI.DisabledScope(!editable))
                    {
                        if (GUILayout.Button("削除", GUILayout.Width(50)))
                        {
                            removeTarget = typeGroup.AllEntries;
                        }
                    }
                }
                if (!typeExpanded) continue;

                foreach (BindingGroup group in typeGroup.Groups)
                {
                    // プロパティの段：まとめて削除
                    int missing = group.Entries.Count(e => e.Missing != MissingKind.None);
                    bool expanded;
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(ChildIndent);
                        expanded = DrawExpandToggle("c:" + group.Key);
                        string label = group.Label + (missing > 0 ? $"   ※見つからない {missing}" : "");
                        GUILayout.Label(label, missing > 0 ? missingLabelStyle : EditorStyles.label);
                        using (new EditorGUI.DisabledScope(!editable))
                        {
                            if (GUILayout.Button("削除", GUILayout.Width(50)))
                            {
                                removeTarget = group.Entries;
                            }
                        }
                    }
                    if (!expanded) continue;

                    // 場所の段：個別に削除
                    foreach (BindingEntry entry in group.Entries)
                    {
                        using (new EditorGUILayout.HorizontalScope())
                        {
                            GUILayout.Space(ChildIndent * 2 + 16f);
                            bool isMissing = entry.Missing != MissingKind.None;
                            GUILayout.Label(EntryLabel(entry) + (isMissing ? "   ※" + MissingLabel(entry.Missing) : ""),
                                isMissing ? missingLabelStyle : EditorStyles.label);
                            using (new EditorGUI.DisabledScope(!editable))
                            {
                                if (GUILayout.Button("削除", GUILayout.Width(50)))
                                {
                                    removeTarget = new List<BindingEntry> { entry };
                                }
                            }
                        }
                    }
                }
            }
            EditorGUILayout.EndScrollView();

            if (removeTarget != null)
            {
                if (removeTarget.Count > BulkConfirmThreshold &&
                    !EditorUtility.DisplayDialog("確認", $"{removeTarget.Count} 本のカーブを削除します。よろしいですか？（Ctrl+Z で元に戻せます）", "削除する", "キャンセル"))
                {
                    GUIUtility.ExitGUI();
                }
                RemoveBindingsFromClip(removeTarget);
            }
        }

        private void RefreshClipBindings()
        {
            cachedClip = editClip;
            cachedClipRoot = animatorRoot;
            cachedClipBindings = new List<BindingEntry>();
            cachedClipBindingIds = new HashSet<string>();
            cachedClipGroups = new List<BindingTypeGroup>();
            cachedClipMissingCount = 0;
            cachedClipReadOnlyReason = null;
            if (editClip == null) return;
            cachedClipReadOnlyReason = GetReadOnlyReason(editClip);

            IEnumerable<EditorCurveBinding> bindings = AnimationUtility.GetCurveBindings(editClip)
                .Concat(AnimationUtility.GetObjectReferenceCurveBindings(editClip));
            foreach (EditorCurveBinding binding in bindings)
            {
                BindingEntry entry = CreateEntry(binding);
                entry.Missing = animatorRoot != null ? DetectMissing(binding) : MissingKind.None;
                cachedClipBindings.Add(entry);
                cachedClipBindingIds.Add(entry.Id);
                if (entry.Missing != MissingKind.None) cachedClipMissingCount++;
            }
            // 描画のたびにグループ分けし直さないよう、ここで作っておく
            cachedClipGroups = GroupByType(GroupBindings(cachedClipBindings));
        }

        private bool IsEditClipEditable()
        {
            if (editClip == null) return false;
            if (cachedClipBindings == null || editClip != cachedClip) RefreshClipBindings();
            return cachedClipReadOnlyReason == null;
        }

        // 書き換えられない Animation Clip なら理由を返す（編集できるなら null）
        private static string GetReadOnlyReason(AnimationClip clip)
        {
            string path = AssetDatabase.GetAssetPath(clip);
            if (string.IsNullOrEmpty(path)) return "アセットとして保存されていません";
            if ((clip.hideFlags & HideFlags.NotEditable) != 0 || AssetImporter.GetAtPath(path) is ModelImporter)
            {
                return "FBX などのモデルに含まれる Animation Clip です";
            }
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
            if (package != null &&
                package.source != UnityEditor.PackageManager.PackageSource.Embedded &&
                package.source != UnityEditor.PackageManager.PackageSource.Local)
            {
                return "読み取り専用のパッケージに含まれています";
            }
            return null;
        }

        private void RemoveBindingsFromClip(List<BindingEntry> entries)
        {
            Undo.RecordObject(editClip, "Remove Clip Properties");
            foreach (BindingEntry entry in entries)
            {
                if (entry.Binding.isPPtrCurve)
                {
                    AnimationUtility.SetObjectReferenceCurve(editClip, entry.Binding, null);
                }
                else
                {
                    AnimationUtility.SetEditorCurve(editClip, entry.Binding, null);
                }
            }
            SaveEditedClip();
            editMessage = $"{entries.Count} 本のカーブを削除しました（Ctrl+Z で戻せます）。";
        }

        // ---------------- パラメータ検索（両モード共通） ----------------

        private void DrawBindingSearch(string rootError)
        {
            EditorGUILayout.LabelField("パラメータ検索", EditorStyles.boldLabel);
            if (!string.IsNullOrEmpty(rootError))
            {
                EditorGUILayout.HelpBox("Animator Root と検索の範囲を正しく指定すると検索できます。", MessageType.None);
                return;
            }

            if (cachedBindings == null || cachedSearchRoot != searchRoot || cachedBindingRoot != animatorRoot ||
                cachedBindingIncludeInactive != includeInactive)
            {
                RescanBindings();
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                categoryFilter = (BindingCategory)EditorGUILayout.EnumPopup("種類", categoryFilter);
                if (GUILayout.Button("再スキャン", GUILayout.Width(80)))
                {
                    RescanBindings();
                }
            }
            bindingSearchText = EditorGUILayout.TextField(
                new GUIContent("検索", "プロパティ名とオブジェクトのパスを対象に検索します"), bindingSearchText);

            List<BindingTypeGroup> typeGroups = GetSearchGroups();
            EnsureStyles();
            // 検索文字を入れているとき、または「種類」で 1 種類に絞り込んだときは、種類の段を自動で開く
            // （Other は複数の種類が出るので開かない）
            bool forceOpen = !string.IsNullOrEmpty(bindingSearchText) ||
                             (categoryFilter != BindingCategory.All && categoryFilter != BindingCategory.Other);

            int rows = 0;
            bool truncated = false;
            searchScroll = EditorGUILayout.BeginScrollView(searchScroll, GUILayout.Height(240));
            foreach (BindingTypeGroup typeGroup in typeGroups)
            {
                if (rows >= MaxSearchRows) { truncated = true; break; }
                bool typeExpanded = DrawSearchTypeRow(typeGroup, forceOpen);
                rows++;
                if (!typeExpanded) continue;
                foreach (BindingGroup group in typeGroup.Groups)
                {
                    if (rows >= MaxSearchRows) { truncated = true; break; }
                    bool expanded = DrawSearchGroupRow(group);
                    rows++;
                    if (!expanded) continue;
                    foreach (BindingEntry entry in group.Entries)
                    {
                        if (rows >= MaxSearchRows) { truncated = true; break; }
                        DrawSearchEntryRow(entry);
                        rows++;
                    }
                }
            }
            EditorGUILayout.EndScrollView();

            int propertyCount = typeGroups.Sum(t => t.Groups.Count);
            EditorGUILayout.LabelField(
                $"{typeGroups.Count} 種類 / {propertyCount} プロパティ" +
                (truncated ? $"（表示は先頭 {MaxSearchRows} 行まで。検索で絞り込んでください）" : "") +
                "　▶ で開くとプロパティ、さらに開くとオブジェクトごとに選択できます。✓ は Animation Clip に追加済み",
                EditorStyles.miniLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"選択中 カーブ {selectedBindingIds.Count} 本", EditorStyles.boldLabel);
                if (GUILayout.Button("選択解除", GUILayout.Width(80)))
                {
                    selectedBindingIds.Clear();
                }
            }
        }

        // 種類の段：見出しを押すと開閉だけ（選択はしない）。戻り値は開いているかどうか
        private bool DrawSearchTypeRow(BindingTypeGroup typeGroup, bool forceOpen)
        {
            using (new EditorGUILayout.HorizontalScope(typeRowStyle))
            {
                string expandKey = "st:" + typeGroup.Key;
                bool expanded = forceOpen ? DrawForcedOpenMark() : DrawExpandToggle(expandKey);

                int selectedCount = typeGroup.AllEntries.Count(e => selectedBindingIds.Contains(e.Id));

                string label = (IsInClip(typeGroup.AllEntries) ? "✓ " : "") +
                               $"[{typeGroup.Label}]   {typeGroup.Groups.Count} プロパティ / {typeGroup.AllEntries.Count} カーブ" +
                               (selectedCount > 0 ? $"（{selectedCount} 選択）" : "");
                if (GUILayout.Button(label, typeHeaderStyle, GUILayout.MinWidth(50)) && !forceOpen)
                {
                    ToggleExpanded(expandKey);
                    expanded = !expanded;
                }
                return expanded;
            }
        }

        // プロパティの段：押すとグループ内を全選択／全解除。戻り値は開いているかどうか
        private bool DrawSearchGroupRow(BindingGroup group)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(ChildIndent);
                bool expanded = DrawExpandToggle("s:" + group.Key);
                int selectedCount = group.Entries.Count(e => selectedBindingIds.Contains(e.Id));
                bool all = selectedCount == group.Entries.Count;
                string label = (IsInClip(group.Entries) ? "✓ " : "") + group.Label +
                               (selectedCount > 0 && !all ? $"   （{selectedCount}/{group.Entries.Count} 選択）" : "");
                bool now = GUILayout.Toggle(all, label, rowButtonStyle);
                if (now != all)
                {
                    foreach (BindingEntry e in group.Entries)
                    {
                        if (now) selectedBindingIds.Add(e.Id);
                        else selectedBindingIds.Remove(e.Id);
                    }
                }
                return expanded;
            }
        }

        // 場所の段：オブジェクトごとの個別選択
        private void DrawSearchEntryRow(BindingEntry entry)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(ChildIndent * 2 + 16f);
                bool selected = selectedBindingIds.Contains(entry.Id);
                string label = (IsInClip(new[] { entry }) ? "✓ " : "") + EntryLabel(entry);
                bool now = GUILayout.Toggle(selected, label, rowButtonStyle);
                if (now != selected)
                {
                    if (now) selectedBindingIds.Add(entry.Id);
                    else selectedBindingIds.Remove(entry.Id);
                }
            }
        }

        // ▶ / ▼ の開閉トグル。戻り値は開いているかどうか
        private bool DrawExpandToggle(string key)
        {
            bool expanded = expandedGroupKeys.Contains(key);
            bool now = GUILayout.Toggle(expanded, expanded ? "▼" : "▶", EditorStyles.label, GUILayout.Width(16));
            if (now != expanded)
            {
                if (now) expandedGroupKeys.Add(key);
                else expandedGroupKeys.Remove(key);
            }
            return now;
        }

        // 検索中など、常に開いている段の印
        private static bool DrawForcedOpenMark()
        {
            GUILayout.Label("▼", EditorStyles.label, GUILayout.Width(16));
            return true;
        }

        private void ToggleExpanded(string key)
        {
            if (!expandedGroupKeys.Remove(key)) expandedGroupKeys.Add(key);
        }

        private bool IsInClip(IEnumerable<BindingEntry> entries)
        {
            return mode == 1 && editClip != null && cachedClipBindingIds != null &&
                   entries.All(e => cachedClipBindingIds.Contains(e.Id));
        }

        private List<BindingEntry> GetSelectedEntries()
        {
            if (cachedBindings == null) return new List<BindingEntry>();
            return cachedBindings.Where(e => selectedBindingIds.Contains(e.Id)).ToList();
        }

        // 種類・検索文字が変わったときだけ絞り込み結果を作り直す
        private List<BindingTypeGroup> GetSearchGroups()
        {
            string key = $"{categoryFilter}|{bindingSearchText}";
            if (cachedSearchGroups != null && key == cachedSearchKey) return cachedSearchGroups;

            IEnumerable<BindingEntry> filtered = cachedBindings;
            if (categoryFilter != BindingCategory.All)
            {
                filtered = filtered.Where(e => e.Category == categoryFilter);
            }
            if (!string.IsNullOrEmpty(bindingSearchText))
            {
                filtered = filtered.Where(e =>
                    e.BaseName.IndexOf(bindingSearchText, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    e.Binding.path.IndexOf(bindingSearchText, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            cachedSearchGroups = GroupByType(GroupBindings(filtered));
            cachedSearchKey = key;
            return cachedSearchGroups;
        }

        // 検索の範囲の配下の全 GameObject からアニメーション可能なパラメータを集める
        private void RescanBindings()
        {
            cachedSearchRoot = searchRoot;
            cachedBindingRoot = animatorRoot;
            cachedBindingIncludeInactive = includeInactive;
            cachedBindings = new List<BindingEntry>();
            cachedSearchGroups = null;
            if (!string.IsNullOrEmpty(ValidateRoots()))
            {
                selectedBindingIds.Clear();
                return;
            }

            var ids = new HashSet<string>();
            foreach (Transform t in searchRoot.GetComponentsInChildren<Transform>(includeInactive))
            {
                foreach (EditorCurveBinding binding in AnimationUtility.GetAnimatableBindings(t.gameObject, animatorRoot))
                {
                    BindingEntry entry = CreateEntry(binding);
                    if (ids.Add(entry.Id)) cachedBindings.Add(entry);
                }
            }

            // 念のためマテリアルのプロパティはシェーダーから直接も集める（重複は除外）
            foreach (Renderer renderer in GetSearchRenderers())
            {
                string path = GetRelativePath(renderer.transform);
                foreach (Material mat in renderer.sharedMaterials)
                {
                    if (mat == null || mat.shader == null) continue;
                    Shader shader = mat.shader;
                    for (int i = 0; i < shader.GetPropertyCount(); i++)
                    {
                        ShaderPropertyType type = shader.GetPropertyType(i);
                        if (type == ShaderPropertyType.Texture) continue;

                        string[] suffixes;
                        if (type == ShaderPropertyType.Color) suffixes = new[] { ".r", ".g", ".b", ".a" };
                        else if (type == ShaderPropertyType.Vector) suffixes = new[] { ".x", ".y", ".z", ".w" };
                        else suffixes = new[] { "" };

                        foreach (string suffix in suffixes)
                        {
                            EditorCurveBinding binding = EditorCurveBinding.FloatCurve(
                                path, renderer.GetType(), $"material.{shader.GetPropertyName(i)}{suffix}");
                            BindingEntry entry = CreateEntry(binding);
                            if (ids.Add(entry.Id)) cachedBindings.Add(entry);
                        }
                    }
                }
            }

            // 検索の範囲が変わって存在しなくなった選択は外す
            selectedBindingIds.IntersectWith(ids);
        }

        private void AddSelectedBindingsToClip()
        {
            if (!IsEditClipEditable()) return;

            List<BindingEntry> entries = GetSelectedEntries();
            Undo.RecordObject(editClip, "Add Clip Properties");
            int added = 0;
            int skipped = 0;
            foreach (BindingEntry entry in entries)
            {
                // 既にあるカーブは値を壊さないよう触らない
                if (cachedClipBindingIds.Contains(entry.Id))
                {
                    skipped++;
                    continue;
                }

                if (entry.Binding.isPPtrCurve)
                {
                    AnimationUtility.GetObjectReferenceValue(animatorRoot, entry.Binding, out Object reference);
                    var keys = new[] { new ObjectReferenceKeyframe { time = 0f, value = reference } };
                    AnimationUtility.SetObjectReferenceCurve(editClip, entry.Binding, keys);
                }
                else
                {
                    float value = GetCurrentValue(entry);
                    AnimationUtility.SetEditorCurve(editClip, entry.Binding, ConstantCurve(value));
                }
                added++;
            }

            SaveEditedClip();
            selectedBindingIds.Clear();
            editMessage = $"{added} 本のカーブを追加しました（値は現在のシーン上の値）。" +
                          (skipped > 0 ? $"\n既にあった {skipped} 本はそのままにしています。" : "");
        }

        // シーン上の現在値を取得する（取れなければ 0）
        private float GetCurrentValue(BindingEntry entry)
        {
            if (entry.Category == BindingCategory.Material && TryGetMaterialValue(entry.Binding, out float materialValue))
            {
                return materialValue;
            }
            return AnimationUtility.GetFloatValue(animatorRoot, entry.Binding, out float value) ? value : 0f;
        }

        // Renderer の sharedMaterials から該当プロパティの値を読む
        private bool TryGetMaterialValue(EditorCurveBinding binding, out float value)
        {
            value = 0f;
            var renderer = AnimationUtility.GetAnimatedObject(animatorRoot, binding) as Renderer;
            if (renderer == null) return false;

            string prop = binding.propertyName.Substring("material.".Length);
            string component = null;
            Match match = ComponentSuffix.Match(prop);
            if (match.Success)
            {
                component = match.Groups[1].Value;
                prop = prop.Substring(0, match.Index);
            }

            foreach (Material mat in renderer.sharedMaterials)
            {
                if (mat == null || !mat.HasProperty(prop)) continue;
                if (component == null)
                {
                    value = mat.GetFloat(prop);
                    return true;
                }

                bool isColor = "rgba".Contains(component);
                Vector4 v = isColor ? (Vector4)mat.GetColor(prop) : mat.GetVector(prop);
                int index = isColor ? "rgba".IndexOf(component, StringComparison.Ordinal) : "xyzw".IndexOf(component, StringComparison.Ordinal);
                value = v[index];
                return true;
            }
            return false;
        }

        private void SaveEditedClip()
        {
            EditorUtility.SetDirty(editClip);
            AssetDatabase.SaveAssetIfDirty(editClip);
            cachedClipBindings = null;
            cachedMissingRows = null;
        }

        // ---------------- 共通 ----------------

        private static BindingEntry CreateEntry(EditorCurveBinding binding)
        {
            string prop = binding.propertyName;
            BindingCategory category;
            if (prop.StartsWith("material.", StringComparison.Ordinal)) category = BindingCategory.Material;
            else if (prop.StartsWith("blendShape.", StringComparison.Ordinal)) category = BindingCategory.BlendShape;
            else if (binding.type == typeof(GameObject)) category = BindingCategory.GameObject;
            else if (binding.type == typeof(Transform)) category = BindingCategory.Transform;
            else category = BindingCategory.Other;

            // BlendShape 名や参照カーブは接尾辞を外さない
            string baseName = category == BindingCategory.BlendShape || binding.isPPtrCurve
                ? prop
                : ComponentSuffix.Replace(prop, "");

            return new BindingEntry
            {
                Binding = binding,
                Id = $"{binding.path}|{binding.type?.FullName}|{prop}|{binding.isPPtrCurve}",
                Category = category,
                BaseName = baseName,
            };
        }

        // 同じプロパティを全オブジェクト分 1 グループにまとめる
        private static List<BindingGroup> GroupBindings(IEnumerable<BindingEntry> entries)
        {
            var byKey = new Dictionary<string, BindingGroup>();
            foreach (BindingEntry entry in entries)
            {
                // Material は SkinnedMeshRenderer / MeshRenderer をまたいでまとめる
                string typeKey = entry.Category == BindingCategory.Material ? "material" : entry.Binding.type?.FullName;
                string key = $"{typeKey}|{entry.BaseName}|{entry.Binding.isPPtrCurve}";
                if (!byKey.TryGetValue(key, out BindingGroup group))
                {
                    group = new BindingGroup { Key = key, BaseName = entry.BaseName };
                    byKey.Add(key, group);
                }
                group.Entries.Add(entry);
            }

            foreach (BindingGroup group in byKey.Values)
            {
                BindingEntry first = group.Entries[0];
                switch (first.Category)
                {
                    case BindingCategory.Material:
                        group.TypeKey = "material";
                        group.TypeLabel = "Material";
                        break;
                    case BindingCategory.BlendShape:
                        group.TypeKey = "blendshape";
                        group.TypeLabel = "BlendShape";
                        break;
                    default:
                        group.TypeKey = first.Binding.type?.FullName ?? "";
                        group.TypeLabel = first.Binding.type?.Name ?? "?";
                        break;
                }
                int objectCount = group.Entries.Select(e => e.Binding.path).Distinct().Count();
                group.Label = $"{group.BaseName}   {objectCount} オブジェクト";
                group.Entries.Sort((a, b) => string.Compare(EntryLabel(a), EntryLabel(b), StringComparison.OrdinalIgnoreCase));
            }

            return byKey.Values
                .OrderBy(g => g.BaseName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // プロパティの段を種類ごとにまとめる。Material・BlendShape・GameObject・Transform を先頭に、残りは型名の順
        private static List<BindingTypeGroup> GroupByType(List<BindingGroup> groups)
        {
            var byKey = new Dictionary<string, BindingTypeGroup>();
            foreach (BindingGroup group in groups)
            {
                if (!byKey.TryGetValue(group.TypeKey, out BindingTypeGroup typeGroup))
                {
                    typeGroup = new BindingTypeGroup
                    {
                        Key = group.TypeKey,
                        Label = group.TypeLabel,
                        SortOrder = TypeSortOrder(group.TypeKey),
                    };
                    byKey.Add(group.TypeKey, typeGroup);
                }
                typeGroup.Groups.Add(group);
                typeGroup.AllEntries.AddRange(group.Entries);
            }
            return byKey.Values
                .OrderBy(t => t.SortOrder)
                .ThenBy(t => t.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static int TypeSortOrder(string typeKey)
        {
            if (typeKey == "material") return 0;
            if (typeKey == "blendshape") return 1;
            if (typeKey == typeof(GameObject).FullName) return 2;
            if (typeKey == typeof(Transform).FullName) return 3;
            return 4;
        }

        // 場所の段の表示：パス（Color などの成分カーブは、後ろに成分名を付ける）
        private static string EntryLabel(BindingEntry entry)
        {
            string prop = entry.Binding.propertyName;
            string suffix = prop.Length > entry.BaseName.Length && prop.StartsWith(entry.BaseName, StringComparison.Ordinal)
                ? "   " + prop.Substring(entry.BaseName.Length)
                : "";
            return DisplayPath(entry.Binding.path) + suffix;
        }

        private static string DisplayPath(string path)
        {
            return string.IsNullOrEmpty(path) ? "(Animator Root)" : path;
        }
    }
}
