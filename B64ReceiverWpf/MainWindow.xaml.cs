using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

using System.Net.Http;
using System.Linq;
using System.Threading;

// using Newtonsoft.Json.Linq;

namespace B64ReceiverWpf
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {


        private HttpListener? _listener;
        private CancellationTokenSource? _cts;

        // Base64に許可する文字（それ以外を削除してサニタイズ）
        private static readonly Regex _b64Allowed = new Regex(@"[^A-Za-z0-9+/=_-]", RegexOptions.Compiled);

        // JSONから image / image_data / file / data をゆるく抜くフォールバック用
        private static readonly Regex _b64FieldRegex =
            new Regex("\"(?:image|image_data|file|data)\"\\s*:\\s*\"([A-Za-z0-9+/=\\r\\n]+)\"",
                      RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        // data URI や 連続 Base64 を拾うための正規表現
        private static readonly Regex _rxDataUri =
            new Regex(@"data:[^;]+;base64,([A-Za-z0-9+/=]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex _rxB64Run =
            new Regex(@"[A-Za-z0-9+/=]{256,}", RegexOptions.Compiled); // 連続したBase64らしい塊を拾う（最長を採用）

        // HTTPクライアント => ****** 座標 Json 送信用 ****** 
        private static readonly HttpClient _http = new HttpClient();

        // 座標送信用 （既定は「まだ無い」）
        private string _lastPredictionJson = "{\"status\":999,\"prediction\":[]}";

        // ========= /load 用 =========
        private sealed class CropDto
        {
            public int top { get; set; }
            public int bottom { get; set; }
            public int left { get; set; }
            public int right { get; set; }
        }

        private sealed class AreaDto
        {
            public int area_min { get; set; }
            public int area_max { get; set; }
        }

        private string? _loadedModelName;
        private float _loadedThreshold;
        private CropDto? _loadedCrop;
        private AreaDto? _loadedArea;


        // ========= /load 用 ========= END


        public MainWindow()
        {
            InitializeComponent();

            // 固定値
            UrlBox.Text = "http://127.0.0.1:5000/";
            EndpointBox.Text = "predict";

        }


        // ========= スタートボタン
        private void StartBtn_Click(object sender, RoutedEventArgs e)
        {

            try
            {
                StartServer();

                StartBtn.IsEnabled = false; // スタートボタン無効化
                StopBtn.IsEnabled = true; // ストップボタン有効化

                AppendLog($"[START] Listening {UrlBox.Text}{TrimSlashes(EndpointBox.Text)}/  (POST only)");
                AppendLog($"Sample: curl -X POST {UrlBox.Text}{TrimSlashes(EndpointBox.Text)}/ -H \"Content-Type: application/json\" -d \"{{\\\"image\\\":\\\"BASE64...\\\"}}\"");
            
            }
            catch (Exception ex)
            {
                AppendLog("[ERROR] " + ex.Message);
                MessageBox.Show(ex.Message, "Start error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ========= ストップボタン
        private void StopBtn_Click(object sender, RoutedEventArgs e)
        {
            StopServer();

            StartBtn.IsEnabled = true; // スタートボタン有効化
            StopBtn.IsEnabled = false; // ストップボタン無効化

            AppendLog("[STOP] Listener stopped");
        }


        private static string TrimSlashes(string s)
        {
            return (s ?? string.Empty).Trim().Trim('/').Trim();
        }


        private void StartServer()
        {
            if (_listener != null) return; // すでに起動している

            // URLの整形
            var baseUrl = UrlBox.Text.Trim();
            if (!baseUrl.EndsWith("/")) baseUrl += "/";

            var endpoint = TrimSlashes(EndpointBox.Text);

            var prefix = baseUrl + endpoint + "/"; // エンドポイント  /predict/
            var loadPrefix = baseUrl + "load/"; // エンドポイント /load/

            _listener = new HttpListener();

            _listener.Prefixes.Add(prefix);
            _listener.Prefixes.Add(loadPrefix);

            _listener.Start();

            _cts = new CancellationTokenSource();
            //  _ = Task.Run () => AcceptLoopAsync(_cts.Token);

            Task.Factory.StartNew(() => AcceptLoopAsync(_cts.Token),
                                 _cts.Token,
                                 TaskCreationOptions.LongRunning,
                                 TaskScheduler.Default);

        }

        private void StopServer()
        {
            try
            {
                _cts?.Cancel();                 // 受信ループに終了通知
            }
            catch { }

            try
            {
                _listener?.Stop(); // HttpListenerを停止
                _listener?.Close(); // リソース解放

            } catch
            {
                _cts = null;
                _listener = null;
            }
        }

        private async Task AcceptLoopAsync(CancellationToken  ct)
        {

            try
            {
                while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening) // リスナーが有効な間
                {
                    HttpListenerContext? ctx = null;
                    try
                    {
                        ctx = await _listener.GetContextAsync(); // リクエスト待ち

                    }
                    catch (ObjectDisposedException)
                    {
                        break; // リスナーが閉じられた
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        AppendLog("[ACCEPT ERROR] " + ex.Message);
                        continue;
                    }

                    _ = Task.Run(() => HandleRequestAsync(ctx!), ct); // リクエスト処理を非同期で実行

                   


                }
            }
            finally
            {
                AppendLog("[LOOP] Accept loop finished.");
            }
                
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {

            //********* 座標 送信用 *********
            var path = ctx.Request.Url.AbsolutePath.TrimEnd('/');
            AppendLog($"[REQ] {ctx.Request.HttpMethod} {path}  CT={ctx.Request.ContentType}  Len={ctx.Request.ContentLength64}");

            // === クロスオリジン対策
            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                AddCorsHeaders(ctx.Response); // CORSヘッダ追加
                ctx.Response.StatusCode = (int)HttpStatusCode.NoContent; // 204 
                ctx.Response.Close();
                return;
            }

            // エンドポイント チェック
            if (ctx.Request.HttpMethod == "GET" && (path.EndsWith("/predict") || path.EndsWith("/predict/alive")))
            {
                await WriteJsonAsync(ctx, HttpStatusCode.OK, new { status = "alive" });
                return;
            }

            // 最新予測の取得（Vueがポーリング）
            if (ctx.Request.HttpMethod == "GET" && path.EndsWith("/predict/latest"))
            {
                await WriteJsonAsync(ctx, HttpStatusCode.OK, _lastPredictionJson);
                return;
                
            }

            // 予測JSONの受け取り（外部/自分からプッシュ）
            if (ctx.Request.HttpMethod == "POST" && path.EndsWith("/predict/push"))
            {
                using var sr2 = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8); // ボディ読み取り
                var raw = await sr2.ReadToEndAsync(); // ボディ読み取り

                // status & prediction が含まれるか
                try
                {
                    using var doc2 = JsonDocument.Parse(raw); // JSON解析
                    var root2 = doc2.RootElement; // ルート要素
                    if (!root2.TryGetProperty("status", out _) || !root2.TryGetProperty("prediction", out _))
                    {
                        await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { error = "JSONにstatusまたはpredictionプロパティが見つからない error。" });
                        return;
                    }

                    // 問題なければ保存
                    _lastPredictionJson = raw; // 保存
                    Dispatcher.Invoke(() => AppendLog("[PUSH] Received prediction JSON.")); // ログ表示
                    await WriteJsonAsync(ctx, HttpStatusCode.OK, new { ok = true }); // OKレスポンス

                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { error = "JSON解析エラー: " + ex.Message });
                }

                return;
            }

            // ****************************************************************
            // ********** /load: 学習済みモデル読み込み（POST）**********
            // ****************************************************************
            if (ctx.Request.HttpMethod == "POST" && path.EndsWith("/load"))
            {
                // JSONボディを読む
                using var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
                var raw = await sr.ReadToEndAsync(); // ボディ読み取り

                try
                {

                    using var doc = JsonDocument.Parse(raw); // JSON解析
                    var root = doc.RootElement; // ルート要素

                    // model_name (必須)
                    if (!root.TryGetProperty("model_name", out var m) || m.ValueKind != JsonValueKind.String) 
                    {
                        await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { status = 999, error = "model_name が不正" });
                        return;
                    }

                    // threshold (必須)
                    if (!root.TryGetProperty("crop", out var c) || c.ValueKind != JsonValueKind.Object)
                    {
                        await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { status = 999, error = "crop が不正" });
                    }

                    var modelName = m.GetString() ?? ""; // モデル名
                    float threshold = 0f;

                    // crop (必須)
                    if (root.TryGetProperty("threshold", out var t))
                    {
                        threshold = t.ValueKind switch
                        {
                            JsonValueKind.Number => (float)t.GetDouble(), // doubleをfloatに変換
                            JsonValueKind.String when float.TryParse(t.GetString(), out var f) => f,
                            _ => 0f // 不正
                        };

                        if (threshold < -1f) threshold = -1f; // -1以下は-1に
                        if (threshold > 1f) threshold = 1f; // 1以上は1に

                        // crop の取得
                        var crop = new CropDto
                        {
                            top = c.GetProperty("top").GetInt32(),
                            bottom = c.GetProperty("bottom").GetInt32(),
                            left = c.GetProperty("left").GetInt32(),
                            right = c.GetProperty("right").GetInt32()
                        };

                        // area (任意)
                        AreaDto? area = null;
                        // area の取得
                        if (root.TryGetProperty("area", out var a) && a.ValueKind == JsonValueKind.Object)
                        {
                            area = new AreaDto
                            {
                                area_min = a.GetProperty("area_min").GetInt32(), // 0以上
                                area_max = a.GetProperty("area_max").GetInt32(), // 0以上
                            };
                        }

                        // 状態に保存（疑似ロード完了）
                        _loadedModelName = modelName;
                        _loadedThreshold = threshold;
                        _loadedCrop = crop;
                        _loadedArea = area;

                        await Dispatcher.BeginInvoke(new Action(() =>
                            AppendLog($"[LOAD] model={modelName}, th={threshold}, crop=({crop.left},{crop.top})-({crop.right},{crop.bottom})")));

                        // 仕様：status は int、成功=0
                        await WriteJsonAsync(ctx, HttpStatusCode.OK, new { status = 0 });

                    }

                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { status = 999, error = "JSON解析エラー: " + ex.Message });


                }

                return;
            }


            // ****************************************************************
            // **********/load: 現在ロード中モデルの取得（GET）**********
            // ****************************************************************
            if (ctx.Request.HttpMethod == "GET" && path.EndsWith("/load"))
            {
                if (string.IsNullOrEmpty(_loadedModelName) || _loadedCrop == null)
                {
                    await WriteJsonAsync(ctx, HttpStatusCode.OK, new { status = 999 }); // 仕様の「その他エラー」扱い
                    return;
                }

                // 仕様に合わせたプロパティ名で返す
                var payload = new
                {
                    status = 0,
                    model_name = _loadedModelName,
                    threshold = _loadedThreshold,
                    crop = new
                    {
                        top = _loadedCrop.top,
                        bottom = _loadedCrop.bottom,
                        left = _loadedCrop.left,
                        right = _loadedCrop.right
                    }
                    // area を返す必要があればここに追加
                    // , area = _loadedArea == null ? null : new { area_min = _loadedArea.area_min, area_max = _loadedArea.area_max }
                };

                await WriteJsonAsync(ctx, HttpStatusCode.OK, payload);
                return;

            }

            // ****************************************************************
            // **********/load: ロード状態の破棄（DELETE）**********
            // ****************************************************************
            if (ctx.Request.HttpMethod == "DELETE" && path.EndsWith("/load"))
            {
                _loadedModelName = null;
                _loadedCrop = null;
                _loadedArea = null;
                _loadedThreshold = 0f;

                await Dispatcher.BeginInvoke(new Action(() => AppendLog("[LOAD] cleared"))); // ログ表示
                await WriteJsonAsync(ctx, HttpStatusCode.OK, new { status = 0 });
                return;
            }



            // ****************************************************************
            // ********** /predict リクエスト処理 (画像取得用) ********* 
            // ****************************************************************
            try
                { 
                // ＊＊＊＊＊＊＊＊＊ 処理が増えてきたら , EndsWith で分岐を入れる　＊＊＊＊＊＊＊ // 25_0910 ではまだ入れない
                if (ctx.Request.HttpMethod != "POST")
                {
                    await WriteJsonAsync(ctx, HttpStatusCode.MethodNotAllowed, new { error = "POST only" });
                    return;
                }

                string body; // リクエストボディ

                using (var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8))
                {
                    body = await sr.ReadToEndAsync(); // ボディ読み取り
                    AppendLog($"[ログ ******] {ctx.Request.HttpMethod} len={body?.Length:N0}");
                }

                string? b64 = TryExtractBase64(body); // Base64抽出

                if (string.IsNullOrEmpty(b64))
                {
                    AppendLog("[WARN] Base64 not found. dump head/tail of body.");
                    var head = body.Length > 500 ? body.Substring(0, 500) : body;
                    var tail = body.Length > 500 ? body.Substring(body.Length - 500) : "";
                    AppendLog("HEAD >>> " + head.Replace("\r", "\\r").Replace("\n", "\\n"));
                    if (!string.IsNullOrEmpty(tail))
                        AppendLog("TAIL >>> " + tail.Replace("\r", "\\r").Replace("\n", "\\n"));

                    await WriteJsonAsync(ctx, HttpStatusCode.BadRequest,
                        new { error = "JSONにimage/base64文字列が見つかりませんでした。" });
                    return;
                }


                // サニタイズ（改行・空白・余計な語を除去）
                b64 = _b64Allowed.Replace(b64!, "");

                // Base64 長さを 4 の倍数に調整（= が足りないケース救済）
                int mod = b64.Length % 4;
                if (mod != 0) b64 = b64.PadRight(b64.Length + (4 - mod), '=');


                byte[] imageBytes; // デコード用

                try
                {
                    imageBytes = Convert.FromBase64String(b64); // Base64デコード
                }
                catch(Exception)
                {
                    await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { error = "Base64デコードに失敗しました。" });
                    return;
                }

                // BitmapImageへ（UIスレッドで表示）
                var bmp = BytesToBitmapImage(imageBytes);
                if(bmp == null)
                {
                    await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { error = "画像として読み込めませんでした。" });
                    return;
                }

                // UIスレッドで画像表示
                await Dispatcher.InvokeAsync(() =>
                {
                    DisplayImage.Source = bmp;
                    AppendLog($"[OK] Received image: {bmp.PixelWidth}x{bmp.PixelHeight}, {imageBytes.Length:N0} bytes");
                });

                // 返す座標
                var prediction = new object[]   // 配列でも List<object> でも可
                {
                    new object[] { new[] { 100, 150 }, 0 }, // [[x,y], area]
                    new object[] { new[] { 100, 151 }, 0 },
                };

                // JSON の返却（status=0, prediction=[ [[100,150],0], [[100,151],0] ]）
                await WriteJsonAsync(ctx, HttpStatusCode.OK, new
                {
                    status = 0,
                    prediction = prediction
                });

                // width = bmp.PixelWidth, // とりあえず
                // height = bmp.PixelHeight // とりあえず


            }
            catch (Exception ex)
            {
                try { await WriteJsonAsync(ctx, HttpStatusCode.InternalServerError, new { error = ex.Message }); } catch { }
                AppendLog("[HANDLE ERROR] " + ex);
            }
        }


        private static BitmapImage? BytesToBitmapImage(byte[] bytes)
        {

            try
            {
                using var ms = new MemoryStream(bytes); // メモリストリームにバイト配列を書き込む
                var image = new BitmapImage(); // BitmapImageを作成

                image.BeginInit(); // 初期化開始
                image.CacheOption = BitmapCacheOption.OnLoad; // キャッシュオプションを設定
                image.StreamSource = ms; // ストリームを設定
                image.EndInit(); // 初期化終了

                image.Freeze(); // 別スレッドからでも使えるように

                return image; 
            }
            catch
            {
                return null; // 変換失敗
            }

        }



        // Base64らしい文字かどうか（かなり緩い）
        private static bool IsLikelyBase64Char(char ch) =>
         (ch >= 'A' && ch <= 'Z') ||
         (ch >= 'a' && ch <= 'z') ||
         (ch >= '0' && ch <= '9') ||
         ch == '+' || ch == '/' || ch == '=' || ch == '\r' || ch == '\n';

        // Base64らしい文字列かどうか（かなり緩い）
        private static bool LooksLikeBase64(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length < 100) return false;
            foreach (var ch in s)
                if (!IsLikelyBase64Char(ch)) return false;
            return true;
        }

        // Base64抽出（JSONの "image" / "image_data" / "file" / "data" フィールド、または生Base64、data URI、連続Base64塊）

        private string? TryExtractBase64(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;

            // 0) 生Base64（JSONじゃない）ケース
            var trimmed = body.Trim();
            if (trimmed.Length > 100 && trimmed[0] != '{' && LooksLikeBase64(trimmed))
                return trimmed.Replace("\r", "").Replace("\n", "");

            // 1) シンプル高速パース："image" → ':' → 直後の '"' ～ 次の '"'
            string[] keys = { "\"image\"", "\"image_data\"", "\"file\"", "\"data\"" };
            foreach (var k in keys)
            {
                int keyIdx = body.IndexOf(k, StringComparison.OrdinalIgnoreCase);
                if (keyIdx < 0) continue;

                int colon = body.IndexOf(':', keyIdx + k.Length);
                if (colon < 0) continue;

                // 値の開始の '"' を探す（空白スキップ）
                int i = colon + 1;
                while (i < body.Length && char.IsWhiteSpace(body[i])) i++;
                if (i >= body.Length || body[i] != '\"') continue;

                int start = i + 1;
                int end = body.IndexOf('\"', start);
                if (end < 0) continue;

                var candidate = body.Substring(start, end - start);
                if (LooksLikeBase64(candidate))
                    return candidate.Replace("\r", "").Replace("\n", "");
            }

            // 2) JSONパース（許容設定つき）
            try
            {
                using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowTrailingCommas = true });
                var root = doc.RootElement;
                if (TryGetCaseInsensitive(root, "image", out var v) && !string.IsNullOrEmpty(v)) return v;
                if (TryGetCaseInsensitive(root, "image_data", out v) && !string.IsNullOrEmpty(v)) return v;
                if (TryGetCaseInsensitive(root, "file", out v) && !string.IsNullOrEmpty(v)) return v;
                if (TryGetCaseInsensitive(root, "data", out v) && !string.IsNullOrEmpty(v)) return v;
            }
            catch
            {
                // 3) 正規表現フォールバック
                var m = System.Text.RegularExpressions.Regex.Match(
                    body,
                    "\"(?:image|image_data|file|data)\"\\s*:\\s*\"([A-Za-z0-9+/=\\r\\n]+)\"",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline
                );
                if (m.Success)
                    return m.Groups[1].Value.Replace("\r", "").Replace("\n", "");
            }

            return null;
        }


        private static bool TryGetCaseInsensitive(JsonElement root, string key, out string? value)
        {
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    value = prop.Value.GetString();
                    return true;
                }
            }
            value = null;
            return false;
        }


        private async Task WriteJsonAsync(HttpListenerContext ctx, HttpStatusCode code, object payload)
        {
            // レスポンス設定
            string json = payload is string s
                ? s
                 : JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });

            // UTF-8バイト列に変換
            var buf = Encoding.UTF8.GetBytes(json);

            ctx.Response.StatusCode = (int)code;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentEncoding = Encoding.UTF8;

            AddCorsHeaders(ctx.Response); // CORSヘッダ追加

            ctx.Response.ContentLength64 = buf.Length; // コンテンツ長
            await ctx.Response.OutputStream.WriteAsync(buf, 0, buf.Length); // 書き込み
            ctx.Response.Close(); // レスポンスを閉じる
        }

        private void AppendLog(string msg)
        {
            Dispatcher.Invoke(() =>
            {
                LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}\n");
                LogBox.ScrollToEnd(); // 常に最新行を表示
            });
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            StopServer(); // ウィンドウが閉じられたらサーバー停止
        }

        // ======== サーバへ POST 送信 , json座標 送信用
        private async Task<bool> PostPredictionAsync(string destUrl, int status, IEnumerable<(int x, int y)> coords, CancellationToken ct = default)
        {
            var payload = new
            {
                status = status,
                prediction = coords.Select(p => new[] { p.x, p.y }).ToArray()
            };

            var json = JsonSerializer.Serialize(payload); // JSONシリアライズ
            using var content = new StringContent(json, Encoding.UTF8, "application/json"); // JSONコンテンツ
            var resp = await _http.PostAsync(destUrl, content, ct); // POST送信
            resp.EnsureSuccessStatusCode(); // 成功ステータスコードでなければ例外

            return true;

        }

        /**
         *  ======== CROS ヘルパ , クロスオリジン対策
         */
        private void AddCorsHeaders(HttpListenerResponse res)
        {
            res.Headers["Access-Control-Allow-Origin"] = "*"; // すべてのオリジンを許可
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS"; // 許可するHTTPメソッド
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type"; // 許可するヘッダー
        }


        /**
         * 
         * ======= Json 座標送信 ボタン
         */
        private async void SendSamplePrediction_Click(object sender, RoutedEventArgs e)
        {

            try
            {
                // 自分自身にPOST（/predict/push）
                var baseUrl = UrlBox.Text.Trim();
                if (!baseUrl.EndsWith("/")) baseUrl += "/";

                var endpoint = TrimSlashes(EndpointBox.Text);
                var dest = baseUrl + endpoint + "/push"; // 送信先URL

                var coords = new List<(int x, int y)> { (100, 150), (200, 151), (200, 120), (310, 130) };

                await PostPredictionAsync(dest, 0, coords); // 送信
                AppendLog(dest + " へサンプル座標を送信完了。");

            }
            catch (Exception ex)
            {
                AppendLog("[POST ERROR, 座標送信エラー ] " + ex.Message);
                MessageBox.Show(ex.Message, "POST error, 座標送信エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }

        }




    }


}