using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

/// <summary>
/// ジェスチャ系のUDPをまとめて受信する常駐スクリプト（DontDestroyOnLoad）
/// ・9998 "GESTURE_DETECTED"（Getのジェスチャ）
/// ・9997 "PREGESTURE" / "NOT_PREGESTURE"（毎フレーム送られてくる）
/// ポートを開くのはこのスクリプトだけ。アプリ終了まで開いたままにする。
/// 各スクリプトは GestureInputHub.Instance から値を読むだけにする。
///
/// 使い方
///   if (GestureInputHub.Instance.ConsumeGesture()) { ... }   // Getが来ていたらtrue（読んだら消える）
///   bool pre = GestureInputHub.Instance.IsPreGesture;          // PREGESTURE中か
///
/// ・タイトルシーンなどに置いておけばInspectorの設定が使われる。
///   置いていないシーンを直接再生したときは、最初に使われた時点で自動で作られる（既定の設定）。
/// ・シーンが切り替わったら、それまでに来ていたGetは捨てる。
/// </summary>
public class GestureInputHub : MonoBehaviour
{
    [Header("UDPポート")]
    public int gesturePort = 9998;
    public int preGesturePort = 9997;

    [Header("受け取り方")]
    [Tooltip("Getが来てからこの秒数以内に読まれなければ捨てる（読む側が止まっている間に来たGetが、後から反応しないようにする）")]
    public float gestureMaxAge = 0.3f;
    [Tooltip("PREGESTUREがこの秒数届かなければ「PREGESTUREではない」とみなす（Pythonが止まったときに、止まったままにならないようにする）")]
    public float preGestureTimeout = 0.5f;

    [Header("デバッグ")]
    [Tooltip("キーでジェスチャを疑似入力できるようにする")]
    public bool enableDebugKeys = true;
    [Tooltip("押すと「Getが来た」ことにする")]
    public KeyCode debugGestureKey = KeyCode.G;
    [Tooltip("押している間は「PREGESTURE中」にする")]
    public KeyCode debugPreGestureKey = KeyCode.P;
    [Tooltip("受信状況を画面左下に表示する")]
    public bool showDebugInfo = false;

    // ------------------------------------------------------------
    // シングルトン
    // ------------------------------------------------------------
    private static GestureInputHub instance;
    private static bool quitting = false;

    /// <summary>どのシーンからでも使える。シーンになければ自動で作る</summary>
    public static GestureInputHub Instance
    {
        get
        {
            if (instance == null && !quitting)
            {
                instance = FindObjectOfType<GestureInputHub>();
                if (instance == null)
                {
                    var go = new GameObject("GestureInputHub (auto)");
                    instance = go.AddComponent<GestureInputHub>(); // Awakeで受信を開始する
                    Debug.Log("[GestureInputHub] シーンに無かったので自動で作成しました（既定の設定）");
                }
            }
            return instance;
        }
    }

    // ------------------------------------------------------------
    // 受信データ（受信スレッドとメインスレッドで共有）
    // ------------------------------------------------------------
    private static readonly Stopwatch clock = Stopwatch.StartNew(); // スレッドから使える時計
    private static double Now => clock.Elapsed.TotalSeconds;

    private readonly object lockObj = new object();
    private bool gesturePending = false;
    private double gestureTime = -999;
    private int gestureCount = 0;          // 受信したGetの合計（デバッグ用）
    private string lastPreMessage = "";
    private double lastPreTime = -999;
    private int preMessageCount = 0;

    private bool debugPreHeld = false;

    private UdpClient gestureClient, preClient;
    private Thread gestureThread, preThread;
    private volatile bool running = false;

    /// <summary>受信したGetの合計数（デバッグ表示用）</summary>
    public int GestureCount { get { lock (lockObj) return gestureCount; } }

    /// <summary>PREGESTURE中か（一定時間届かなければfalse）</summary>
    public bool IsPreGesture
    {
        get
        {
            if (debugPreHeld) return true;
            lock (lockObj)
            {
                return lastPreMessage == "PREGESTURE" && Now - lastPreTime <= preGestureTimeout;
            }
        }
    }

    /// <summary>
    /// Getが来ていればtrueを返し、そのGetを使用済みにする（1回のGetで1回だけtrue）
    /// 古すぎるGet（gestureMaxAgeより前）は捨ててfalse
    /// </summary>
    public bool ConsumeGesture()
    {
        lock (lockObj)
        {
            if (!gesturePending) return false;
            gesturePending = false;
            return Now - gestureTime <= gestureMaxAge;
        }
    }

    /// <summary>来ていたGetを捨てる（シーン開始直後など、受け付けない時間に使う）</summary>
    public void ClearGesture()
    {
        lock (lockObj) gesturePending = false;
    }

    // ------------------------------------------------------------
    // ライフサイクル
    // ------------------------------------------------------------
    void Awake()
    {
        if (instance != null && instance != this)
        {
            // すでに常駐しているものがある（タイトルに戻ったときなど）
            Destroy(gameObject);
            return;
        }
        instance = this;
        transform.SetParent(null); // DontDestroyOnLoadはルートのオブジェクトにしか効かない
        DontDestroyOnLoad(gameObject);

        StartReceivers();
    }

    void OnEnable() { SceneManager.sceneLoaded += OnSceneLoaded; }
    void OnDisable() { SceneManager.sceneLoaded -= OnSceneLoaded; }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        // 前のシーンで来ていたGetが、新しいシーンで反応しないように捨てる
        ClearGesture();
    }

    void Update()
    {
        if (!enableDebugKeys)
        {
            debugPreHeld = false;
            return;
        }

        if (Input.GetKeyDown(debugGestureKey))
        {
            RegisterGesture();
            Debug.Log("[GestureInputHub] デバッグキーでGetを入力しました");
        }
        debugPreHeld = Input.GetKey(debugPreGestureKey);
    }

    void OnApplicationQuit()
    {
        quitting = true;
        StopReceivers();
    }

    void OnDestroy()
    {
        if (instance == this)
        {
            StopReceivers();
            instance = null;
        }
    }

    // ------------------------------------------------------------
    // UDP
    // ------------------------------------------------------------
    private void StartReceivers()
    {
        running = true;
        gestureClient = OpenPort(gesturePort);
        preClient = OpenPort(preGesturePort);

        if (gestureClient != null)
        {
            gestureThread = new Thread(() => ReceiveLoop(gestureClient, OnGestureMessage)) { IsBackground = true };
            gestureThread.Start();
        }
        if (preClient != null)
        {
            preThread = new Thread(() => ReceiveLoop(preClient, OnPreGestureMessage)) { IsBackground = true };
            preThread.Start();
        }
    }

    private UdpClient OpenPort(int port)
    {
        try
        {
            var client = new UdpClient();
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            Debug.Log($"[GestureInputHub] UDP受信開始: ポート{port}");
            return client;
        }
        catch (Exception e)
        {
            Debug.LogError($"[GestureInputHub] UDP初期化エラー(ポート{port}): {e.Message}" +
                           "（他のスクリプトがまだこのポートを開いていないか確認してください）");
            return null;
        }
    }

    private void ReceiveLoop(UdpClient client, Action<string> onMessage)
    {
        IPEndPoint ep = new IPEndPoint(IPAddress.Any, 0);
        while (running)
        {
            try
            {
                byte[] data = client.Receive(ref ep); // 届くまで待つ（Closeすると例外で抜ける）
                onMessage(Encoding.UTF8.GetString(data).Trim());
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (!running) break; }
            catch (Exception e)
            {
                if (running) Debug.LogWarning($"[GestureInputHub] 受信エラー: {e.Message}");
            }
        }
    }

    private void OnGestureMessage(string message)
    {
        if (message == "GESTURE_DETECTED") RegisterGesture();
    }

    private void RegisterGesture()
    {
        lock (lockObj)
        {
            gesturePending = true;
            gestureTime = Now;
            gestureCount++;
        }
    }

    private void OnPreGestureMessage(string message)
    {
        lock (lockObj)
        {
            lastPreMessage = message;
            lastPreTime = Now;
            preMessageCount++;
        }
    }

    private void StopReceivers()
    {
        if (!running) return;
        running = false;

        // 先にソケットを閉じて Receive の待ちを解除してから、スレッドの終了を待つ（止まらないように）
        try { gestureClient?.Close(); } catch { }
        try { preClient?.Close(); } catch { }
        gestureThread?.Join(100);
        preThread?.Join(100);

        gestureClient = preClient = null;
        gestureThread = preThread = null;
        Debug.Log("[GestureInputHub] UDP受信を停止しました");
    }

    void OnGUI()
    {
        if (!showDebugInfo) return;

        string pre; int count, preCount; double preAge;
        lock (lockObj)
        {
            pre = lastPreMessage; count = gestureCount; preCount = preMessageCount; preAge = Now - lastPreTime;
        }

        GUILayout.BeginArea(new Rect(10, Screen.height - 110, 520, 100));
        GUILayout.Label("=== GestureInputHub ===");
        GUILayout.Label($"Get({gesturePort}): 受信 {count} 回   [{debugGestureKey}] で疑似入力");
        GUILayout.Label($"PREGESTURE({preGesturePort}): {(IsPreGesture ? "中" : "なし")}  最後: {(string.IsNullOrEmpty(pre) ? "-" : pre)} " +
                        $"({(preCount > 0 ? $"{preAge:F1}秒前" : "未受信")})   [{debugPreGestureKey}] 押している間は中");
        GUILayout.EndArea();
    }
}