# Animation Clip Editor

Animation Clip の生成・パラメータ編集・Missing（参照切れ）の検索と修正を、1 つのウィンドウで行う Unity エディタ拡張です。
VRChat アバターのギミック制作など、Animation Clip をたくさん扱う作業を効率化するために作りました。

- 対象 Unity：2022.3
- 依存パッケージ：なし（Unity 標準の機能だけで動作します）
- 表示言語：日本語

## 主な機能

### Clip 生成
- 検索で選んだパラメータから Animation Clip を作ります。
- 「ON / OFF の Animation Clip を作成」にチェックを入れると `名前_On.anim` と `名前_Off.anim` の 2 つを、外すと値を入れた `名前.anim` を 1 つ作ります。
- 表示/非表示（`m_IsActive`）や Enabled などの ON/OFF 型のパラメータには、自動で ON=1 / OFF=0 が入ります。

### Clip 編集
- 既存の Animation Clip に入っているパラメータ（カーブ）の一覧を表示し、追加・削除ができます。
- 追加したパラメータには、その時点のシーン上の値が入ります。数値の細かい調整は、Unity の Animation ウィンドウで行う想定です。
- FBX 内や読み取り専用パッケージ内の Animation Clip は、編集できないため追加・削除が無効になります。

### パラメータ検索（Clip 生成・Clip 編集で共通）
- Material のシェーダープロパティだけでなく、BlendShape・Transform・GameObject の表示/非表示・各コンポーネントの値など、Animation ウィンドウの「Add Property」と同じ範囲から検索できます。
- 「種類」での絞り込みと、プロパティ名・オブジェクトのパスでの文字検索ができます。
- 検索結果は「種類（`[VRCContactReceiver]` など）→ プロパティ → オブジェクト」の 3 段で表示されます。プロパティごとのまとめ選択と、`▶` で開いてオブジェクトごとの個別選択ができます。

### Missing 修正
- Animation Clip 1 つ、または Animator Controller 内の全 Animation Clip を対象に、参照切れのカーブを検索します。
- 検知する Missing は次の 3 種類です。
  - オブジェクトなし：パスの先にオブジェクトが無い
  - コンポーネントなし：オブジェクトはあるが、対象のコンポーネントが無い
  - プロパティなし：BlendShape 名やマテリアルのプロパティが無い
- 行ごとに「付け替え」か「削除」を選び、チェックした行をまとめて適用します。
  - パスの付け替え：同じ名前のオブジェクトを自動で候補に出します。手動でオブジェクトを指定することもできます。親の名前が変わった場合は、子のパスもまとめて直ります。
  - プロパティ名の付け替え：そのオブジェクトに実在する BlendShape・シェーダープロパティから選びます。
- 「バックアップを残す」（初期値 ON）で、書き換える Animation Clip を `Assets/AnimationClipEditor/Backup/日時/` に複製してから修正します。
- 適用した修正は Ctrl+Z でまとめて元に戻せます。

## インストール

### ALCOM / VCC から
1. ALCOM または VCC の「リポジトリを追加」に、次の URL を入力します。
   `https://reis-mawile.github.io/vpm-repos/index.json`
2. プロジェクトの管理画面で「Animation Clip Editor」を追加します。

### 手動
1. このリポジトリの内容を、Unity プロジェクトの `Packages/jp.reis-mawile.animation-clip-editor/` に置きます。
2. Unity に戻ると自動で読み込まれます。

## 使い方
1. メニューの **Tools > REIS's Tools > Animation Clip Editor** でウィンドウを開きます。
2. 上部の欄を指定します。
   - **Animator Root**：Animator が付いているオブジェクト（アバターのルートなど）。Animation Clip 内のパスの基準になります。
   - **検索の範囲**：このオブジェクトと子孫を検索の対象にします。アバター全体から探す場合は Animator Root と同じものを指定します。
   - **非アクティブも含める**：非表示のオブジェクトも検索の対象にします。
3. 「Clip 生成」「Clip 編集」「Missing 修正」のタブを切り替えて使います。

## 注意
- Animation Clip を書き換える機能があります。大事なデータは、事前にバックアップを取ってから使ってください。
- 生成した Animation Clip の既定の出力先は `Assets/AnimationClipEditor/Generated` です。ウィンドウで変更できます。

## ライセンス
[MIT License](LICENSE)
