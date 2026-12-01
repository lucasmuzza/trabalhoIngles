using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// View for the adverb duel. DuelManager (network logic) calls into this; it never touches netcode.
/// Elements are looked up by name from DuelScreen.uxml.
/// </summary>
public class DuelScreen : UIScreen
{
    [Header("Typewriter")]
    [SerializeField] private float phraseCharsPerSecond = 45f;
    [SerializeField] private float optionStagger = 0.07f;

    [Header("Correct (green, lift, fade)")]
    [SerializeField] private float correctHold = 0.3f;
    [Tooltip("Should be >= the transition duration of .typed-word--lift in the USS.")]
    [SerializeField] private float correctLiftTime = 0.75f;

    [Header("Wrong (red, shake)")]
    [SerializeField] private float shakeDuration = 0.35f;
    [SerializeField] private float shakeStrength = 14f;     // pixels
    [SerializeField] private float shakeFrequency = 45f;
    [SerializeField] private float holdAfterWrong = 0.25f;

    [Header("Timer")]
    [SerializeField] private float lowTimeThreshold = 5f;

    // USS class names
    private const string ChipClass = "option-chip";
    private const string ChipHidden = "option-chip--hidden";
    private const string CorrectClass = "typed-word--correct";
    private const string LiftClass = "typed-word--lift";
    private const string WrongClass = "typed-word--wrong";
    private const string BumpClass = "lives-label--bump";
    private const string LowClass = "timer-bar-fill--low";

    private class TypedSlot
    {
        public Label label;
        public Coroutine anim;
    }

    private readonly TypedSlot _mine = new TypedSlot();
    private readonly TypedSlot _theirs = new TypedSlot();

    private Label _phrase, _status, _timerLabel, _myLives, _oppLives;
    private VisualElement _options, _timerFill;
    private bool _bound;

    private Coroutine _revealRoutine;
    private string _currentSentence = "";
    private readonly List<Label> _chips = new List<Label>();

    private bool _timerRunning;
    private float _timeLeft, _timeTotal;
    private int _lastMine = -1, _lastTheirs = -1;

    // ============================================================ LIFECYCLE
    protected override void Start()
    {
        if (!EnsureBound())
            Debug.LogError("[DuelScreen] Couldn't find 'duel-root' in the UIDocument.", this);

        base.Start();   // registers with UISystem (needs visualizationRoot set first)
    }

    public override void Show()
    {
        EnsureBound();
        base.Show();
    }

    protected override void Update()
    {
        base.Update();

        if (!_timerRunning || !_bound) return;
        _timeLeft = Mathf.Max(0f, _timeLeft - Time.deltaTime);
        UpdateTimerUI();
    }

    // Looked up lazily because the UIDocument builds its tree in OnEnable, which can run after our Awake.
    private bool EnsureBound()
    {
        if (_bound) return true;
        if (uiDocument == null) return false;

        VisualElement root = uiDocument.rootVisualElement;
        if (root == null) return false;

        VisualElement duelRoot = root.Q<VisualElement>("duel-root");
        if (duelRoot == null) return false;

        rootVisualElement = root;
        visualizationRoot = duelRoot;

        _phrase = root.Q<Label>("phrase-label");
        _status = root.Q<Label>("status-label");
        _timerLabel = root.Q<Label>("timer-label");
        _timerFill = root.Q<VisualElement>("timer-bar-fill");
        _myLives = root.Q<Label>("my-lives-label");
        _oppLives = root.Q<Label>("opp-lives-label");
        _options = root.Q<VisualElement>("options-container");
        _mine.label = root.Q<Label>("my-typed-label");
        _theirs.label = root.Q<Label>("opp-typed-label");

        _bound = true;
        return true;
    }

    // ============================================================ PUBLIC API
    public void SetStatus(string msg)
    {
        if (EnsureBound() && _status != null) _status.text = msg;
    }

    public void SetLives(int mine, int theirs)
    {
        if (!EnsureBound()) return;

        if (_myLives != null)
        {
            _myLives.text = $"You: {mine}";
            if (_lastMine >= 0 && mine < _lastMine) Pulse(_myLives, BumpClass, 180);
        }
        if (_oppLives != null)
        {
            _oppLives.text = $"Opponent: {theirs}";
            if (_lastTheirs >= 0 && theirs < _lastTheirs) Pulse(_oppLives, BumpClass, 180);
        }

        _lastMine = mine;
        _lastTheirs = theirs;
    }

    /// <summary>Starts the sentence typewriter, pops the options in, and starts the timer.</summary>
    public void ShowPhrase(string sentence, string[] options, float timeLimit)
    {
        if (!EnsureBound()) return;

        StopReveal();
        _currentSentence = sentence ?? "";
        _revealRoutine = StartCoroutine(RevealRoutine(_currentSentence, options));
        StartTimer(timeLimit);
    }

    /// <summary>Plain typing update (cancels any running feedback animation on that slot).</summary>
    public void SetTyping(bool isLocal, string text)
    {
        if (!EnsureBound()) return;
        TypedSlot slot = isLocal ? _mine : _theirs;
        CancelFeedback(slot);
        if (slot.label != null) slot.label.text = text ?? "";
    }

    /// <summary>Correct: green + punch, then lift and fade. Wrong: red + shake.</summary>
    public void ShowAnswerFeedback(bool isLocal, string text, bool correct)
    {
        if (!EnsureBound()) return;
        TypedSlot slot = isLocal ? _mine : _theirs;
        if (slot.label == null) return;

        CancelFeedback(slot);
        slot.label.text = text ?? "";
        slot.anim = StartCoroutine(correct ? CorrectRoutine(slot) : WrongRoutine(slot));
    }

    public void ClearTyping()
    {
        if (!EnsureBound()) return;
        ResetSlot(_mine);
        ResetSlot(_theirs);
    }

    /// <summary>Round ended: freeze the timer and show the sentence/options fully.</summary>
    public void StopRound()
    {
        _timerRunning = false;
        CompleteReveal();
    }

    // ============================================================ TIMER
    private void StartTimer(float seconds)
    {
        _timeTotal = Mathf.Max(0.01f, seconds);
        _timeLeft = seconds;
        _timerRunning = true;
        UpdateTimerUI();
    }

    private void UpdateTimerUI()
    {
        if (_timerLabel != null) _timerLabel.text = Mathf.CeilToInt(_timeLeft).ToString();

        if (_timerFill != null)
        {
            float pct = Mathf.Clamp01(_timeLeft / _timeTotal) * 100f;
            _timerFill.style.width = new StyleLength(Length.Percent(pct));
            _timerFill.EnableInClassList(LowClass, _timeLeft <= lowTimeThreshold);
        }
    }

    // ============================================================ PHRASE REVEAL
    private IEnumerator RevealRoutine(string sentence, string[] options)
    {
        _options.Clear();
        _chips.Clear();

        if (options != null)
        {
            foreach (string o in options)
            {
                var chip = new Label(o);
                chip.AddToClassList(ChipClass);
                chip.AddToClassList(ChipHidden);
                _options.Add(chip);
                _chips.Add(chip);
            }
        }

        // typewriter on the sentence
        _phrase.text = Partial(sentence, 0);
        int shown = 0;
        float acc = 0f;
        while (shown < sentence.Length)
        {
            acc += Time.deltaTime * phraseCharsPerSecond;
            int target = Mathf.Min(sentence.Length, (int)acc);
            if (target != shown)
            {
                shown = target;
                _phrase.text = Partial(sentence, shown);
                // hook: play a tiny "tick" sound here
            }
            yield return null;
        }
        _phrase.text = sentence;

        // options pop in one by one (the USS transition does the animation)
        foreach (Label chip in _chips)
        {
            chip.RemoveFromClassList(ChipHidden);
            yield return new WaitForSeconds(optionStagger);
        }

        _revealRoutine = null;
    }

    // Unrevealed characters stay in the text but are transparent, so the layout never re-wraps.
    private static string Partial(string s, int visible)
    {
        if (visible >= s.Length) return s;
        return s.Substring(0, visible) + "<color=#00000000>" + s.Substring(visible) + "</color>";
    }

    private void StopReveal()
    {
        if (_revealRoutine != null) { StopCoroutine(_revealRoutine); _revealRoutine = null; }
    }

    private void CompleteReveal()
    {
        if (!_bound) return;
        StopReveal();
        if (_phrase != null) _phrase.text = _currentSentence;
        foreach (Label chip in _chips) chip.RemoveFromClassList(ChipHidden);
    }

    // ============================================================ FEEDBACK ANIMATIONS
    private IEnumerator CorrectRoutine(TypedSlot slot)
    {
        yield return null;   // let the label's base style resolve so the transitions play

        slot.label.AddToClassList(CorrectClass);                 // green + punch
        yield return new WaitForSecondsRealtime(correctHold);

        slot.label.AddToClassList(LiftClass);                    // lift + fade
        yield return new WaitForSecondsRealtime(correctLiftTime);

        ResetSlot(slot);
    }

    private IEnumerator WrongRoutine(TypedSlot slot)
    {
        yield return null;

        slot.label.AddToClassList(WrongClass);                   // red

        // shake via style.left: 'translate' is in the USS transition list, so it would lag/smooth the shake
        float t = 0f;
        while (t < shakeDuration)
        {
            t += Time.unscaledDeltaTime;
            float damping = 1f - Mathf.Clamp01(t / shakeDuration);
            float offset = Mathf.Sin(t * shakeFrequency) * shakeStrength * damping;
            slot.label.style.left = offset;
            yield return null;
        }
        slot.label.style.left = StyleKeyword.Null;

        yield return new WaitForSecondsRealtime(holdAfterWrong);
        ResetSlot(slot);
    }

    private void CancelFeedback(TypedSlot slot)
    {
        if (slot.anim != null) { StopCoroutine(slot.anim); slot.anim = null; }
        if (slot.label == null) return;
        slot.label.RemoveFromClassList(CorrectClass);
        slot.label.RemoveFromClassList(LiftClass);
        slot.label.RemoveFromClassList(WrongClass);
        slot.label.style.left = StyleKeyword.Null;
    }

    private void ResetSlot(TypedSlot slot)
    {
        CancelFeedback(slot);
        if (slot.label != null) slot.label.text = "";
    }

    private static void Pulse(VisualElement element, string cls, long ms)
    {
        element.AddToClassList(cls);
        element.schedule.Execute(() => element.RemoveFromClassList(cls)).ExecuteLater(ms);
    }
}