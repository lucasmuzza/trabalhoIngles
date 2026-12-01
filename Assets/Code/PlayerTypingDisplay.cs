using System.Collections;
using TMPro;
using UnityEngine;

/// <summary>
/// Put this on the PLAYER PREFAB, next to a child TMP_Text (World Space / TextMeshPro 3D)
/// positioned above the head. Shows whatever the player is typing with a typewriter effect,
/// and plays green "lift + fade" / red "shake" feedback when an answer is evaluated.
/// </summary>
public class PlayerTypingDisplay : MonoBehaviour
{
    [SerializeField] private TMP_Text label;
    [SerializeField] private float charsPerSecond = 25f;
    [Tooltip("Rotate the label to face the camera (useful in 3D).")]
    [SerializeField] private bool faceCamera = false;

    [Header("Correct (green, lift, fade)")]
    [SerializeField] private Color correctColor = new Color(0.25f, 0.9f, 0.35f);
    [Tooltip("In local units. For a world-space label try 0.5 - 1.5; for a canvas label try 50 - 100.")]
    [SerializeField] private float liftDistance = 1f;
    [SerializeField] private float correctDuration = 0.9f;
    [SerializeField, Range(0f, 1f)] private float fadeStartsAt = 0.4f;
    [SerializeField] private float punchScale = 1.25f;

    [Header("Wrong (red, shake)")]
    [SerializeField] private Color wrongColor = new Color(0.95f, 0.25f, 0.25f);
    [Tooltip("In local units. Try 0.1 - 0.3 for world space; 10 - 15 for a canvas label.")]
    [SerializeField] private float shakeStrength = 0.15f;
    [SerializeField] private float shakeDuration = 0.35f;
    [SerializeField] private float shakeFrequency = 45f;
    [SerializeField] private float holdAfterWrong = 0.25f;

    private string _target = "";
    private float _visible;

    private Transform _labelTf;
    private Vector3 _basePos;
    private Vector3 _baseScale;
    private Color _normalColor;
    private Coroutine _anim;
    private bool _animating;

    private void Awake()
    {
        if (label == null) label = GetComponentInChildren<TMP_Text>();
        if (label == null) return;

        _labelTf = label.transform;
        _basePos = _labelTf.localPosition;
        _baseScale = _labelTf.localScale;
        _normalColor = label.color;
    }

    // ------------------------------------------------------------ TYPING
    public void SetText(string newText)
    {
        CancelAnimation();   // normal typing always cancels any feedback animation
        newText ??= "";

        if (string.IsNullOrEmpty(newText))
        {
            _target = "";
            _visible = 0f;
            Refresh();
            return;
        }

        int common = 0;
        int max = Mathf.Min(_target.Length, newText.Length);
        while (common < max && _target[common] == newText[common]) common++;

        _visible = Mathf.Min(_visible, common);
        _target = newText;

        if (_visible > _target.Length)
            _visible = _target.Length;

        Refresh();
    }

    // ---------------------------------------------------------- FEEDBACK
    /// <summary>Plays the correct (green, lift, fade) or wrong (red, shake) animation on the word.</summary>
    public void ShowResult(string text, bool correct)
    {
        if (label == null) return;

        CancelAnimation();

        // show the whole word immediately, no typewriter during feedback
        _target = text ?? "";
        _visible = _target.Length;
        label.text = _target;

        _animating = true;
        _anim = StartCoroutine(correct ? CorrectRoutine() : WrongRoutine());
    }

    private void CancelAnimation()
    {
        if (_anim != null) { StopCoroutine(_anim); _anim = null; }
        _animating = false;
        ResetVisual();
    }

    private void ResetVisual()
    {
        if (label == null) return;
        label.color = _normalColor;
        _labelTf.localPosition = _basePos;
        _labelTf.localScale = _baseScale;
    }

    private IEnumerator CorrectRoutine()
    {
        float t = 0f;
        while (t < 1f)
        {
            t += Time.unscaledDeltaTime / correctDuration;
            float k = Mathf.Clamp01(t);

            // ease-out lift
            float eased = 1f - Mathf.Pow(1f - k, 3f);
            _labelTf.localPosition = _basePos + Vector3.up * (liftDistance * eased);

            // quick scale punch that settles back
            float punch = Mathf.Lerp(punchScale, 1f, Mathf.Clamp01(k * 4f));
            _labelTf.localScale = _baseScale * punch;

            // stay solid, then fade out
            float alpha = k < fadeStartsAt ? 1f : 1f - (k - fadeStartsAt) / (1f - fadeStartsAt);
            Color c = correctColor; c.a = alpha;
            label.color = c;

            yield return null;
        }

        FinishAnimation();
    }

    private IEnumerator WrongRoutine()
    {
        label.color = wrongColor;

        float t = 0f;
        while (t < shakeDuration)
        {
            t += Time.unscaledDeltaTime;
            float damping = 1f - Mathf.Clamp01(t / shakeDuration);
            float offset = Mathf.Sin(t * shakeFrequency) * shakeStrength * damping;
            _labelTf.localPosition = _basePos + Vector3.right * offset;
            yield return null;
        }
        _labelTf.localPosition = _basePos;

        yield return new WaitForSecondsRealtime(holdAfterWrong);

        FinishAnimation();
    }

    private void FinishAnimation()
    {
        _anim = null;
        _animating = false;
        _target = "";
        _visible = 0f;
        label.text = "";
        ResetVisual();
    }

    // ------------------------------------------------------------ UPDATE
    private void Update()
    {
        if (_animating) return;   // typewriter pauses while feedback plays

        if (_visible < _target.Length)
        {
            _visible = Mathf.Min(_target.Length, _visible + charsPerSecond * Time.deltaTime);
            Refresh();
        }
    }

    private void LateUpdate()
    {
        if (faceCamera && label != null && Camera.main != null)
            label.transform.rotation = Camera.main.transform.rotation;
    }

    private void Refresh()
    {
        if (label == null) return;
        int count = Mathf.Clamp(Mathf.FloorToInt(_visible), 0, _target.Length);
        label.text = count > 0 ? _target.Substring(0, count) : "";
    }
}