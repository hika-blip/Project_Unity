using UnityEngine;
using UnityEngine.SceneManagement;
using System.Collections;
using TMPro;

/// <summary>
/// 観察シーン（Observation）から、Getのジェスチャで選択画面へ戻る
/// ・Getのジェスチャ（UDP 9998）は GestureInputHub がまとめて受信している。このスクリプトはポートを開かない
/// ・シーン開始直後の一定時間はGetを受け付けない（入った直後に手を動かして戻ってしまわないように）
/// ・Getを受け付けたら「もどるよ！」などの文字を表示してから移動する
/// ・このセッションでまだクイズをしていなければ、クイズシーンを経由する
/// ・デバッグ用に、キーボードでも戻れる
///
/// ※クラス名はシーンに付いているコンポーネントの参照を保つため、前のまま（WristCursorSceneController）
/// </summary>
public class WristCursorSceneController : MonoBehaviour
{
    [Header("Getで戻る")]
    [Tooltip("シーン開始からこの秒数はGetを受け付けない（この間に来たGetは捨てる）")]
    public float ignoreGestureTime = 2.0f;

    [Header("戻るときの表示")]
    [Tooltip("戻るときに表示するテキスト（最初は非表示にしておく）")]
    public TextMeshProUGUI backText;
    [Tooltip("表示する文字")]
    public string backMessage = "もどるよ！";
    [Tooltip("文字を表示してから、シーンを移動するまでの秒数")]
    public float backDelay = 1.0f;

    [Header("効果音（任意。空欄なら鳴らさない）")]
    [Tooltip("効果音を鳴らすAudioSource（空欄なら自動で追加）")]
    public AudioSource sfxSource;
    [Tooltip("戻ることが決まったときの音")]
    public AudioClip decideSound;
    [Range(0f, 1f)] public float decideVolume = 1.0f;
    [Tooltip("決定の音が鳴り終わるまでシーン移動を待つ（オフだと音が途中で切れることがある）")]
    public bool waitForDecideSound = true;

    [Header("Scene Transition Settings")]
    [Tooltip("遷移先のシーン名")]
    public string targetSceneName = "Observation_selecter";

    [Tooltip("このセッションでまだクイズをしていなければ、こちらのシーンへ移動する（空欄ならクイズなし）")]
    public string quizSceneName = "Quiz";

    [Tooltip("デバッグ用：オンにすると毎回クイズシーンを経由する")]
    public bool debugAlwaysShowQuiz = false;

    [Header("Keyboard Input（デバッグ用）")]
    [Tooltip("戻るためのキー")]
    public KeyCode backKey = KeyCode.Escape;

    [Tooltip("代替キー")]
    public KeyCode alternativeBackKey = KeyCode.Backspace;

    [Header("Debug")]
    public bool showDebugInfo = false;

    private float startTime;
    private bool isTransitioning = false;

    void Start()
    {
        startTime = Time.time;

        // 効果音用AudioSourceの準備
        if (sfxSource == null)
        {
            sfxSource = gameObject.AddComponent<AudioSource>();
        }
        sfxSource.playOnAwake = false;
        sfxSource.loop = false;
        sfxSource.spatialBlend = 0f; // 2D音声

        if (backText != null)
        {
            backText.gameObject.SetActive(false);
        }

        // ジェスチャの受信は GestureInputHub が行う（無ければ自動で作られる）。前のシーンのGetは捨てる
        GestureInputHub.Instance.ClearGesture();
    }

    void Update()
    {
        if (isTransitioning) return;

        // キーボード入力チェック（デバッグ用）
        if (Input.GetKeyDown(backKey) || Input.GetKeyDown(alternativeBackKey))
        {
            StartCoroutine(TransitionToScene("Key"));
            return;
        }

        // Getのジェスチャ
        GestureInputHub hub = GestureInputHub.Instance;
        if (hub == null) return;

        bool gesture = hub.ConsumeGesture(); // 受け付けない時間に来たGetも、ここで受け取って捨てる
        if (gesture && Time.time - startTime >= ignoreGestureTime)
        {
            StartCoroutine(TransitionToScene("Gesture"));
        }
    }

    // ------------------------------------------------------------
    // シーン遷移
    // ------------------------------------------------------------
    IEnumerator TransitionToScene(string reason)
    {
        if (isTransitioning) yield break;
        isTransitioning = true;

        Debug.Log($"WristCursorSceneController: 観察を終了します（{reason}）");
        if (UserSessionManager.Instance != null && UserSessionManager.Instance.IsUserActive)
        {
            UserSessionManager.Instance.RecordCustomEvent("ObserveEnd", $"Reason={reason}");
        }

        // 「もどるよ！」を表示して、決定の音を鳴らす
        if (backText != null)
        {
            backText.text = backMessage;
            backText.gameObject.SetActive(true);
        }
        PlaySfx(decideSound, decideVolume);

        // このセッションでまだクイズをしていなければクイズシーンへ（見つからなければ選択画面へ）
        string sceneToLoad = targetSceneName;
        int targetSceneIndex = -1;
        bool goQuiz = !string.IsNullOrEmpty(quizSceneName) && (!SessionFlags.QuizDone || debugAlwaysShowQuiz);
        if (goQuiz)
        {
            targetSceneIndex = FindSceneIndex(quizSceneName);
            if (targetSceneIndex >= 0)
            {
                sceneToLoad = quizSceneName;
            }
            else
            {
                Debug.LogWarning($"WristCursorSceneController: Quiz scene '{quizSceneName}' not found. Going to '{targetSceneName}' instead.");
            }
        }
        if (targetSceneIndex < 0)
        {
            targetSceneIndex = FindSceneIndex(targetSceneName);
        }

        // 文字を見せる時間（決定の音が長ければ、鳴り終わるまで）待つ
        float wait = backDelay;
        if (waitForDecideSound && decideSound != null)
        {
            wait = Mathf.Max(wait, decideSound.length);
        }
        yield return new WaitForSeconds(wait);

        if (targetSceneIndex >= 0)
        {
            Debug.Log($"WristCursorSceneController: Loading scene '{sceneToLoad}' (index {targetSceneIndex})");
            SceneManager.LoadScene(targetSceneIndex);
        }
        else
        {
            Debug.LogError($"WristCursorSceneController: Scene '{targetSceneName}' not found in build settings!");
            Debug.LogError("Make sure the scene is added to File > Build Settings > Scenes In Build");
            isTransitioning = false;
            if (backText != null) backText.gameObject.SetActive(false);
        }
    }

    void PlaySfx(AudioClip clip, float volume)
    {
        if (sfxSource != null && clip != null)
        {
            sfxSource.PlayOneShot(clip, volume);
        }
    }

    int FindSceneIndex(string sceneName)
    {
        for (int i = 0; i < SceneManager.sceneCountInBuildSettings; i++)
        {
            string scenePath = SceneUtility.GetScenePathByBuildIndex(i);
            string sceneNameInBuild = System.IO.Path.GetFileNameWithoutExtension(scenePath);

            // 大文字小文字を無視して比較
            if (sceneNameInBuild.Equals(sceneName, System.StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    [ContextMenu("Test Scene Transition")]
    public void TestTransition()
    {
        StartCoroutine(TransitionToScene("ContextMenu"));
    }

    void OnGUI()
    {
        if (!showDebugInfo) return;
        float remain = Mathf.Max(0f, ignoreGestureTime - (Time.time - startTime));
        GUILayout.BeginArea(new Rect(10, 10, 480, 80));
        GUILayout.Label("=== Observe End (Get) ===");
        GUILayout.Label(remain > 0f ? $"Getを受け付けるまで: {remain:F1}秒" : "Get受付中");
        GUILayout.Label($"移動中: {isTransitioning}");
        GUILayout.EndArea();
    }
}