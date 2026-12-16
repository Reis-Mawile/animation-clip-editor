using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace ReisMawile.AnimationClipEditor
{
    /// <summary>
    /// Animation Clip の生成・パラメータ編集・Missing の検索と修正を行うウィンドウ。
    /// このファイルは共通の入力欄と「Clip 生成」タブを扱う。
    /// </summary>
    public partial class AnimationClipEditorWindow : EditorWindow
    {
        // ---- 入力 ----
        private int mode; // 0: Clip 生成, 1: Clip 編集, 2: Missing 修正
        private GameObject animatorRoot;
        private GameObject searchRoot;
        private bool includeInactive = true;
        private bool createOnOff = true;
        private float onValue = 1f;
        private float offValue = 0f;
        private float singleValue = 0f;
        private string outputFolder = "Assets/AnimationClipEditor/Generated";
        private string fileName = "";

        // ---- 表示用 ----
        private Vector2 windowScroll;
        private string resultMessage = "";

        private const float SecondKeyTime = 1f / 60f;

        [MenuItem("Tools/REIS's Tools/Animation Clip Editor")]
        private static void Open()
        {
            GetWindow<AnimationClipEditorWindow>("Animation Clip Editor");
        }

        private void OnGUI()
        {
            windowScroll = EditorGUILayout.BeginScrollView(windowScroll);

            EditorGUILayout.LabelField("対象", EditorStyles.boldLabel);
            animatorRoot = (GameObject)EditorGUILayout.ObjectField(
                new GUIContent("Animator Root", "Animator が付いているオブジェクト（Animation Clip 内のパスの基準）"),
                animatorRoot, typeof(GameObject), true);
            searchRoot = (GameObject)EditorGUILayout.ObjectField(
                new GUIContent("検索の範囲", "このオブジェクトと子孫を検索の対象にします（アバター全体なら Animator Root と同じものを指定）"),
                searchRoot, typeof(GameObject), true);
            includeInactive = EditorGUILayout.Toggle(
                new GUIContent("非アクティブも含める", "検索の範囲にある非アクティブ（非表示）のオブジェクトも検索の対象にします"),
                includeInactive);

            string rootError = ValidateRoots();
            if (!string.IsNullOrEmpty(rootError))
            {
                EditorGUILayout.HelpBox(rootError, MessageType.Error);
            }

            EditorGUILayout.Space();
            mode = GUILayout.Toolbar(mode, new[] { "Clip 生成", "Clip 編集", "Missing 修正" });
            if (mode == 2)
            {
                EditorGUILayout.Space();
                DrawMissingFix();
                if (!string.IsNullOrEmpty(missingMessage))
                {
                    EditorGUILayout.HelpBox(missingMessage, MessageType.Info);
                }
                EditorGUILayout.EndScrollView();
                return;
            }
            if (mode == 1)
            {
                EditorGUILayout.Space();
                DrawClipEditor(rootError);
                EditorGUILayout.EndScrollView();
                return;
            }

            EditorGUILayout.Space();
            DrawBindingSearch(rootError);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("値", EditorStyles.boldLabel);
            createOnOff = EditorGUILayout.ToggleLeft("ON / OFF の Animation Clip を作成（外すと 1 つだけ作成）", createOnOff);
            if (createOnOff)
            {
                onValue = EditorGUILayout.FloatField("ON 値", onValue);
                offValue = EditorGUILayout.FloatField("OFF 値", offValue);
                EditorGUILayout.LabelField("表示/非表示・Enabled などの ON/OFF 型は、ON=1 / OFF=0 が自動で入ります。", EditorStyles.miniLabel);
            }
            else
            {
                singleValue = EditorGUILayout.FloatField("値", singleValue);
            }

            EditorGUILayout.Space();
            DrawOutputSettings();

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(!string.IsNullOrEmpty(rootError) || selectedBindingIds.Count == 0))
            {
                if (GUILayout.Button(createOnOff ? "ON / OFF の Animation Clip を生成" : "Animation Clip を生成", GUILayout.Height(30)))
                {
                    Generate();
                }
            }

            if (!string.IsNullOrEmpty(resultMessage))
            {
                EditorGUILayout.HelpBox(resultMessage, MessageType.Info);
            }

            EditorGUILayout.EndScrollView();
        }

        // Animator Root と検索の範囲の関係をチェックし、問題があればメッセージを返す
        private string ValidateRoots()
        {
            if (animatorRoot == null) return "Animator Root を指定してください。";
            if (animatorRoot.GetComponent<Animator>() == null) return "Animator Root に Animator がありません。";
            if (searchRoot == null) return "検索の範囲を指定してください。";
            if (searchRoot != animatorRoot && !searchRoot.transform.IsChildOf(animatorRoot.transform))
            {
                return "検索の範囲が Animator Root の子孫ではありません。";
            }
            return null;
        }

        private void DrawOutputSettings()
        {
            EditorGUILayout.LabelField("出力", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                outputFolder = EditorGUILayout.TextField("出力フォルダ", outputFolder);
                if (GUILayout.Button("選択", GUILayout.Width(50)))
                {
                    string selected = EditorUtility.OpenFolderPanel("出力フォルダ", "Assets", "");
                    string relative = ToAssetsRelativePath(selected);
                    if (relative != null)
                    {
                        outputFolder = relative;
                    }
                    else if (!string.IsNullOrEmpty(selected))
                    {
                        EditorUtility.DisplayDialog("エラー", "プロジェクトの Assets フォルダ内を選んでください。", "OK");
                    }
                    GUI.FocusControl(null);
                }
            }
            fileName = EditorGUILayout.TextField(
                new GUIContent("ファイル名", "空欄なら選んだプロパティ名を使います（1 種類だけ選んでいるとき）。ON/OFF 作成時は _On / _Off が付きます"), fileName);
        }

        private List<Renderer> GetSearchRenderers()
        {
            if (searchRoot == null) return new List<Renderer>();
            return searchRoot.GetComponentsInChildren<Renderer>(includeInactive)
                .Where(r => r is SkinnedMeshRenderer || r is MeshRenderer)
                .ToList();
        }

        private void Generate()
        {
            List<BindingEntry> selected = GetSelectedEntries();
            // 参照型（マテリアル差し替えなど）は数値を入れられないので除外する
            List<BindingEntry> entries = selected.Where(e => !e.Binding.isPPtrCurve).ToList();
            int skippedPPtr = selected.Count - entries.Count;
            if (entries.Count == 0)
            {
                EditorUtility.DisplayDialog("エラー", "数値で設定できるパラメータが選ばれていません（参照型は生成モードでは使えません）。", "OK");
                return;
            }

            if (!outputFolder.Replace('\\', '/').StartsWith("Assets", StringComparison.Ordinal))
            {
                EditorUtility.DisplayDialog("エラー", "出力フォルダは Assets から始まるパスにしてください。", "OK");
                return;
            }

            // ファイル名：空欄なら、選んだプロパティが 1 種類のときだけその名前を使う
            string clipBaseName = fileName.Trim();
            if (string.IsNullOrEmpty(clipBaseName))
            {
                List<string> names = entries.Select(e => ToFileBaseName(e.BaseName)).Distinct().ToList();
                if (names.Count != 1)
                {
                    EditorUtility.DisplayDialog("エラー", "複数の種類のプロパティを選んでいるため、ファイル名を入力してください。", "OK");
                    return;
                }
                clipBaseName = names[0];
            }
            clipBaseName = SanitizeFileName(clipBaseName);
            string folder = outputFolder.Replace('\\', '/').TrimEnd('/');
            string[] paths = createOnOff
                ? new[] { $"{folder}/{clipBaseName}_On.anim", $"{folder}/{clipBaseName}_Off.anim" }
                : new[] { $"{folder}/{clipBaseName}.anim" };

            // 上書き確認
            List<string> existing = paths.Where(p => AssetDatabase.LoadAssetAtPath<AnimationClip>(p) != null).ToList();
            if (existing.Count > 0 &&
                !EditorUtility.DisplayDialog("上書き確認", "次のファイルを上書きします。\n" + string.Join("\n", existing), "上書き", "キャンセル"))
            {
                return;
            }

            EnsureFolder(folder);

            if (createOnOff)
            {
                SaveClip(BuildClip(Path.GetFileNameWithoutExtension(paths[0]), entries, onValue, 1f), paths[0]);
                SaveClip(BuildClip(Path.GetFileNameWithoutExtension(paths[1]), entries, offValue, 0f), paths[1]);
            }
            else
            {
                SaveClip(BuildClip(Path.GetFileNameWithoutExtension(paths[0]), entries, singleValue, singleValue), paths[0]);
            }
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // 結果をログに出す
            var log = new StringBuilder();
            log.AppendLine($"[AnimationClipEditor] Animation Clip を生成しました：{string.Join(", ", paths)}");
            log.AppendLine($"カーブ {entries.Count} 本：");
            foreach (BindingEntry e in entries)
            {
                log.AppendLine($"  {DisplayPath(e.Binding.path)} : {e.Binding.propertyName} ({e.Binding.type?.Name})");
            }
            Debug.Log(log.ToString());

            resultMessage = $"生成完了：カーブ {entries.Count} 本" +
                            (skippedPPtr > 0 ? $"（参照型 {skippedPPtr} 本は除外）" : "") +
                            "\n" + string.Join("\n", paths);
            EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<AnimationClip>(paths[0]));
        }

        // value：数値パラメータに入れる値、boolValue：表示/非表示・Enabled などの ON/OFF 型に入れる値
        private AnimationClip BuildClip(string clipName, List<BindingEntry> entries, float value, float boolValue)
        {
            var clip = new AnimationClip { name = clipName };
            foreach (BindingEntry entry in entries)
            {
                bool isBool = AnimationUtility.GetEditorCurveValueType(animatorRoot, entry.Binding) == typeof(bool);
                AnimationUtility.SetEditorCurve(clip, entry.Binding, ConstantCurve(isBool ? boolValue : value));
            }
            return clip;
        }

        // "material._Foo" や "blendShape.Foo" から接頭辞を外してファイル名に使う
        private static string ToFileBaseName(string baseName)
        {
            int dot = baseName.IndexOf('.');
            if (baseName.StartsWith("material.", StringComparison.Ordinal) ||
                baseName.StartsWith("blendShape.", StringComparison.Ordinal))
            {
                return baseName.Substring(dot + 1);
            }
            return baseName;
        }

        // 0 秒と 1/60 秒に同じ値を持つ定数カーブ
        private static AnimationCurve ConstantCurve(float value)
        {
            var curve = new AnimationCurve(new Keyframe(0f, value), new Keyframe(SecondKeyTime, value));
            for (int i = 0; i < curve.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Constant);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Constant);
            }
            return curve;
        }

        // 既存アセットがあれば中身だけ差し替えて GUID を保つ
        private static void SaveClip(AnimationClip clip, string path)
        {
            AnimationClip existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            if (existing != null)
            {
                EditorUtility.CopySerialized(clip, existing);
                existing.name = Path.GetFileNameWithoutExtension(path);
                EditorUtility.SetDirty(existing);
                DestroyImmediate(clip);
            }
            else
            {
                AssetDatabase.CreateAsset(clip, path);
            }
        }

        private string GetRelativePath(Transform t)
        {
            return AnimationUtility.CalculateTransformPath(t, animatorRoot.transform);
        }

        // フォルダが無ければ階層ごと作成する
        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            string[] parts = folder.Split('/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    AssetDatabase.CreateFolder(current, parts[i]);
                }
                current = next;
            }
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return name;
        }

        // 絶対パスを Assets から始まる相対パスに変換（プロジェクト外なら null）
        private static string ToAssetsRelativePath(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath)) return null;
            string dataPath = Application.dataPath.Replace('\\', '/');
            string normalized = absolutePath.Replace('\\', '/');
            if (normalized == dataPath) return "Assets";
            if (normalized.StartsWith(dataPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                return "Assets" + normalized.Substring(dataPath.Length);
            }
            return null;
        }
    }
}
