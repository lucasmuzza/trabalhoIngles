using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Manages a 1v1 "complete the sentence with the right adverb" duel.
/// - CLIENTS send typed letters/backspace/submissions to the SERVER via RPC.
/// - The SERVER validates typing/answers and sends the resulting display text
///   and round outcomes back to CLIENTS via RPC.
/// All visuals live in DuelScreen (UI Toolkit).
/// </summary>
public class DuelManager : NetworkBehaviour
{
    // ---------------------------------------------------------------- DATA
    [Serializable]
    public class AdverbPhrase
    {
        [TextArea] public string sentence;   // use ___ where the adverb goes
        public string correctAnswer;
        public string[] options;             // must include the correct answer
    }

    [Header("Duel Settings")]
    [SerializeField] private int startingLives = 3;
    [SerializeField] private float roundTimeLimit = 15f;
    [SerializeField] private float delayBetweenRounds = 2.5f;
    [Tooltip("If true, a wrong answer locks that player out for the rest of the round.")]
    [SerializeField] private bool lockOutOnWrongAnswer = true;
    [Tooltip("If true, server checks that typed prefixes match at least one option.")]
    [SerializeField] private bool restrictToOptionPrefixes = true;

    [Header("Audio")]
    [SerializeField] private AudioSource audioSource;
    [SerializeField] private AudioClip correctClip;
    [SerializeField] private AudioClip wrongClip;
    [SerializeField, Range(0f, 1f)] private float sfxVolume = 1f;

    [Header("Typing")]
    [Tooltip("Submit automatically when the typed word matches an option that no other option extends " +
             "(e.g. 'quick' won't auto-submit if 'quickly' is also an option). Enter always works.")]
    [SerializeField] private bool autoSubmitWhenComplete = true;

    [Header("Phrases (leave empty to use the built-in list)")]
    [SerializeField] private List<AdverbPhrase> customPhrases = new List<AdverbPhrase>();

    [Header("UI")]
    [SerializeField] private DuelScreen screen;
    [Tooltip("Turn off if UISystem already shows the screen for you.")]
    [SerializeField] private bool showScreenOnSpawn = true;

    // ------------------------------------------------------------- EVENTS
    public event Action<ulong> OnRoundWon;
    public event Action<ulong> OnDuelWon;

    // ------------------------------------------------------ NETWORK STATE
    private readonly NetworkVariable<int> _hostLives = new NetworkVariable<int>(3);
    private readonly NetworkVariable<int> _clientLives = new NetworkVariable<int>(3);

    private const ulong NoWinner = ulong.MaxValue;
    private const int MaxTypedLength = 24;
    private const char OptionSeparator = '|';

    // --------------------------------------------------------- SERVER ONLY
    private AdverbPhrase _currentPhrase;
    private string[] _currentServerOptions = Array.Empty<string>();
    private bool _roundActive;
    private bool _duelRunning;
    private readonly HashSet<ulong> _lockedOut = new HashSet<ulong>();
    private readonly Dictionary<ulong, string> _serverTypedByPlayer = new Dictionary<ulong, string>();
    private readonly List<int> _phraseBag = new List<int>();
    private Coroutine _duelRoutine;

    // --------------------------------------------------------- CLIENT ONLY
    private bool _canAnswer;
    private readonly StringBuilder _typed = new StringBuilder();

    // ============================================================ LIFECYCLE
    public override void OnNetworkSpawn()
    {
        _hostLives.OnValueChanged += OnLivesChanged;
        _clientLives.OnValueChanged += OnLivesChanged;

        BindInputEvents();
        if (showScreenOnSpawn && screen != null) screen.Show();
        RefreshLivesUI();
        SetStatus("Waiting for opponent...");

        if (IsServer)
        {
            NetworkManager.OnClientConnectedCallback += HandleClientConnected;
            NetworkManager.OnClientDisconnectCallback += HandleClientDisconnected;
            TryStartDuel();
        }
    }

    public override void OnNetworkDespawn()
    {
        _hostLives.OnValueChanged -= OnLivesChanged;
        _clientLives.OnValueChanged -= OnLivesChanged;

        UnbindInputEvents();

        if (IsServer && NetworkManager != null)
        {
            NetworkManager.OnClientConnectedCallback -= HandleClientConnected;
            NetworkManager.OnClientDisconnectCallback -= HandleClientDisconnected;
        }
    }

    private void PlaySfx(AudioClip clip)
    {
        if (clip == null || audioSource == null) return;
        audioSource.PlayOneShot(clip, sfxVolume);
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void ShowAnswerFeedbackRpc(ulong clientId, string text, bool correct, bool playSound = true)
    {
        bool isLocal = IsLocal(clientId);
        if (screen != null) screen.ShowAnswerFeedback(isLocal, text, correct);

        // only the player who answered hears their own correct / wrong sound
        if (isLocal && playSound)
            PlaySfx(correct ? correctClip : wrongClip);

        if (isLocal) _typed.Clear();
    }

    private void BindInputEvents()
    {
        if (PlayerInputHandler.Instance != null)
        {
            PlayerInputHandler.Instance.OnCharTyped -= HandleCharTyped;
            PlayerInputHandler.Instance.OnBackspacePressed -= HandleBackspace;
            PlayerInputHandler.Instance.OnTypeSubmitPressed -= HandleTypeSubmit;

            PlayerInputHandler.Instance.OnCharTyped += HandleCharTyped;
            PlayerInputHandler.Instance.OnBackspacePressed += HandleBackspace;
            PlayerInputHandler.Instance.OnTypeSubmitPressed += HandleTypeSubmit;
        }
        else
        {
            Debug.LogWarning("[DuelManager] No PlayerInputHandler in the scene - typing won't work.", this);
        }
    }

    private void UnbindInputEvents()
    {
        if (PlayerInputHandler.Instance != null)
        {
            PlayerInputHandler.Instance.OnCharTyped -= HandleCharTyped;
            PlayerInputHandler.Instance.OnBackspacePressed -= HandleBackspace;
            PlayerInputHandler.Instance.OnTypeSubmitPressed -= HandleTypeSubmit;
            PlayerInputHandler.Instance.SetTypingEnabled(false);
        }
    }

    // ======================================================== SERVER: FLOW
    private void HandleClientConnected(ulong clientId) => TryStartDuel();

    private void HandleClientDisconnected(ulong clientId)
    {
        if (!_duelRunning) return;

        _duelRunning = false;
        _roundActive = false;
        if (_duelRoutine != null) StopCoroutine(_duelRoutine);

        ulong winner = clientId == NetworkManager.ServerClientId
            ? FindClientPlayerId()
            : NetworkManager.ServerClientId;

        _serverTypedByPlayer.Clear();
        ClearAllTypingRpc();
        DuelOverRpc(winner);
    }

    private void TryStartDuel()
    {
        if (!IsServer || _duelRunning) return;
        if (NetworkManager.ConnectedClientsIds.Count < 2) return;

        _duelRoutine = StartCoroutine(DuelRoutine());
    }

    public void RestartDuel()
    {
        if (!IsServer) return;
        if (_duelRoutine != null) StopCoroutine(_duelRoutine);
        _duelRunning = false;
        TryStartDuel();
    }

    private IEnumerator DuelRoutine()
    {
        _duelRunning = true;
        _hostLives.Value = startingLives;
        _clientLives.Value = startingLives;
        _phraseBag.Clear();
        _serverTypedByPlayer.Clear();
        ClearAllTypingRpc();

        DuelStartedRpc();

        while (_hostLives.Value > 0 && _clientLives.Value > 0)
        {
            if (delayBetweenRounds > 0f)
                yield return new WaitForSeconds(delayBetweenRounds);

            if (_hostLives.Value <= 0 || _clientLives.Value <= 0)
                break;

            BeginRound();

            float elapsed = 0f;
            while (_roundActive && elapsed < roundTimeLimit)
            {
                elapsed += Time.deltaTime;
                yield return null;
            }

            if (_roundActive)
                EndRound(NoWinner);
        }

        _duelRunning = false;
        ulong winner = _hostLives.Value > 0 ? NetworkManager.ServerClientId : FindClientPlayerId();
        DuelOverRpc(winner);
    }

    private void BeginRound()
    {
        _currentPhrase = PickPhrase();
        _lockedOut.Clear();
        _serverTypedByPlayer.Clear();
        _roundActive = true;

        _currentServerOptions = BuildValidOptions(_currentPhrase);
        string[] shuffled = (string[])_currentServerOptions.Clone();
        Shuffle(shuffled);

        ClearAllTypingRpc();
        ShowPhraseRpc(
            _currentPhrase.sentence,
            string.Join(OptionSeparator, shuffled),
            roundTimeLimit
        );
    }

    private void EndRound(ulong winnerId)
    {
        if (!_roundActive) return;
        _roundActive = false;

        if (winnerId != NoWinner)
        {
            if (winnerId == NetworkManager.ServerClientId) _clientLives.Value = Mathf.Max(0, _clientLives.Value - 1);
            else _hostLives.Value = Mathf.Max(0, _hostLives.Value - 1);
        }

        // Anyone still holding a half-typed word missed: show it as red/shake.
        // (The winner's buffer was already cleared in EvaluateSubmittedAnswer.)
        foreach (var kvp in _serverTypedByPlayer)
        {
            if (!string.IsNullOrEmpty(kvp.Value))
                ShowAnswerFeedbackRpc(kvp.Key, kvp.Value, false, false);
        }
        _serverTypedByPlayer.Clear();

        // NOTE: no ClearAllTypingRpc() here, it would wipe the feedback animation.
        // BeginRound() clears everything before the next phrase.

        string answer = _currentPhrase != null ? _currentPhrase.correctAnswer : "";
        RoundResultRpc(winnerId, answer);
    }

    // ============================================== SERVER: RPC VALIDATION
    [Rpc(SendTo.Server)]
    private void RequestTypeCharRpc(char rawChar, RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (!_roundActive || _lockedOut.Contains(sender)) return;
        if (!char.IsLetter(rawChar)) return;

        string current = _serverTypedByPlayer.TryGetValue(sender, out string existing) ? existing : "";
        if (current.Length >= MaxTypedLength) return;

        string candidate = current + char.ToLowerInvariant(rawChar);

        if (restrictToOptionPrefixes && !AnyOptionStartsWithServer(candidate))
            return;

        _serverTypedByPlayer[sender] = candidate;

        // Server returns the accepted typing state to clients to display.
        SetPlayerTypingRpc(sender, candidate);

        if (autoSubmitWhenComplete && IsCompleteAndUnambiguousServer(candidate))
            EvaluateSubmittedAnswer(sender, candidate);
    }

    [Rpc(SendTo.Server)]
    private void RequestBackspaceRpc(RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (!_roundActive || _lockedOut.Contains(sender)) return;

        string current = _serverTypedByPlayer.TryGetValue(sender, out string existing) ? existing : "";
        if (current.Length == 0) return;

        string updated = current.Substring(0, current.Length - 1);
        _serverTypedByPlayer[sender] = updated;

        SetPlayerTypingRpc(sender, updated);
    }

    [Rpc(SendTo.Server)]
    private void SubmitAnswerRpc(string answer, RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (!_roundActive || _currentPhrase == null || _lockedOut.Contains(sender)) return;
        if (string.IsNullOrWhiteSpace(answer) || answer.Length > MaxTypedLength) return;

        EvaluateSubmittedAnswer(sender, answer.Trim());
    }

    private void EvaluateSubmittedAnswer(ulong sender, string cleaned)
    {
        bool correct = string.Equals(cleaned, _currentPhrase.correctAnswer.Trim(),
                                     StringComparison.OrdinalIgnoreCase);

        Debug.Log($"[DuelManager] Server evaluated '{cleaned}' from player {sender} -> {(correct ? "CORRECT" : "WRONG")}");

        // Clear server-tracked typing and play the green / red feedback on every client
        _serverTypedByPlayer[sender] = "";
        ShowAnswerFeedbackRpc(sender, cleaned, correct);

        if (correct)
        {
            EndRound(sender);
            return;
        }

        if (!lockOutOnWrongAnswer)
        {
            NotifyWrongAnswerRpc(RpcTarget.Single(sender, RpcTargetUse.Temp));
            return;
        }

        _lockedOut.Add(sender);
        NotifyWrongAnswerRpc(RpcTarget.Single(sender, RpcTargetUse.Temp));

        if (_lockedOut.Count >= NetworkManager.ConnectedClientsIds.Count)
            EndRound(NoWinner);
    }

    private bool AnyOptionStartsWithServer(string prefix)
    {
        if (_currentServerOptions == null || _currentServerOptions.Length == 0) return true;
        foreach (string option in _currentServerOptions)
            if (option.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private bool IsCompleteAndUnambiguousServer(string word)
    {
        if (_currentServerOptions == null) return false;

        bool matchesAny = false;
        foreach (string option in _currentServerOptions)
        {
            if (string.Equals(option, word, StringComparison.OrdinalIgnoreCase))
                matchesAny = true;
        }
        if (!matchesAny) return false;

        foreach (string option in _currentServerOptions)
        {
            if (option.Length > word.Length &&
                option.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    // ================================================= CLIENT: SEND INPUT ONLY
    private void HandleCharTyped(char c)
    {
        if (!_canAnswer || _typed.Length >= MaxTypedLength) return;
        if (!char.IsLetter(c)) return;

        _typed.Append(char.ToLowerInvariant(c));
        RequestTypeCharRpc(c);
    }

    private void HandleBackspace()
    {
        if (!_canAnswer || _typed.Length == 0) return;

        _typed.Length--;
        RequestBackspaceRpc();
    }

    private void HandleTypeSubmit()
    {
        if (!_canAnswer || _typed.Length == 0) return;

        string answer = _typed.ToString().Trim();
        _typed.Clear();
        if (string.IsNullOrEmpty(answer)) return;

        SubmitAnswerRpc(answer);
    }

    // ====================================================== CLIENT: RECEIVE RPCS
    private bool IsLocal(ulong clientId) =>
        NetworkManager != null && clientId == NetworkManager.LocalClientId;

    [Rpc(SendTo.ClientsAndHost)]
    private void SetPlayerTypingRpc(ulong clientId, string text)
    {
        bool isLocal = IsLocal(clientId);
        if (screen != null) screen.SetTyping(isLocal, text);

        // Keep local buffer in sync with the server-accepted text
        if (isLocal)
        {
            _typed.Clear();
            if (!string.IsNullOrEmpty(text)) _typed.Append(text);
        }
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void ShowAnswerFeedbackRpc(ulong clientId, string text, bool correct)
    {
        bool isLocal = IsLocal(clientId);
        if (screen != null) screen.ShowAnswerFeedback(isLocal, text, correct);

        if (isLocal) _typed.Clear();   // our buffer is spent after an evaluation
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void ClearAllTypingRpc()
    {
        _typed.Clear();
        if (screen != null) screen.ClearTyping();
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void DuelStartedRpc()
    {
        SetStatus("Duel started! Get ready...");
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void ShowPhraseRpc(string sentence, string joinedOptions, float timeLimit)
    {
        string[] options = string.IsNullOrEmpty(joinedOptions)
            ? Array.Empty<string>()
            : joinedOptions.Split(OptionSeparator);

        if (screen != null) screen.ShowPhrase(sentence, options, timeLimit);

        _typed.Clear();
        _canAnswer = true;
        SetStatus("Type the correct adverb and press Enter!");

        BindInputEvents();
        PlayerInputHandler.Instance?.SetTypingEnabled(true);
    }

    [Rpc(SendTo.SpecifiedInParams)]
    private void NotifyWrongAnswerRpc(RpcParams rpcParams = default)
    {
        _typed.Clear();

        if (!lockOutOnWrongAnswer)
        {
            SetStatus("Not quite! Try another adverb.");
            return;
        }

        _canAnswer = false;
        PlayerInputHandler.Instance?.SetTypingEnabled(false);
        SetStatus("Wrong! Wait for your opponent...");
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void RoundResultRpc(ulong winnerId, string correctAnswer)
    {
        StopTyping();

        if (winnerId == NoWinner)
            SetStatus($"Round over! Answer: \"{correctAnswer}\". Next phrase coming...");
        else if (winnerId == NetworkManager.LocalClientId)
            SetStatus($"Correct! \"{correctAnswer}\" - opponent loses a life! Next phrase...");
        else
            SetStatus($"Opponent answered first! Answer: \"{correctAnswer}\" - you lose a life!");

        OnRoundWon?.Invoke(winnerId);
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void DuelOverRpc(ulong winnerId)
    {
        StopTyping();

        SetStatus(winnerId == NetworkManager.LocalClientId ? "YOU WIN THE DUEL!" : "You lost the duel...");
        OnDuelWon?.Invoke(winnerId);
    }

    private void StopTyping()
    {
        _canAnswer = false;
        _typed.Clear();
        if (screen != null) screen.StopRound();   // freezes timer, finishes typewriter
        PlayerInputHandler.Instance?.SetTypingEnabled(false);
    }

    private void OnLivesChanged(int previous, int current) => RefreshLivesUI();

    private void RefreshLivesUI()
    {
        bool iAmHost = NetworkManager != null && NetworkManager.LocalClientId == NetworkManager.ServerClientId;
        int mine = iAmHost ? _hostLives.Value : _clientLives.Value;
        int theirs = iAmHost ? _clientLives.Value : _hostLives.Value;

        if (screen != null) screen.SetLives(mine, theirs);
    }

    private void SetStatus(string msg)
    {
        if (screen != null) screen.SetStatus(msg);
    }

    // ============================================================= HELPERS
    private ulong FindClientPlayerId()
    {
        if (NetworkManager == null) return NoWinner;
        foreach (ulong id in NetworkManager.ConnectedClientsIds)
            if (id != NetworkManager.ServerClientId) return id;
        return NoWinner;
    }

    private string[] BuildValidOptions(AdverbPhrase phrase)
    {
        var list = new List<string>();
        if (phrase.options != null)
        {
            foreach (string opt in phrase.options)
            {
                if (!string.IsNullOrWhiteSpace(opt))
                    list.Add(opt.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(phrase.correctAnswer))
        {
            bool hasCorrect = false;
            foreach (string opt in list)
            {
                if (string.Equals(opt, phrase.correctAnswer.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    hasCorrect = true;
                    break;
                }
            }
            if (!hasCorrect)
                list.Add(phrase.correctAnswer.Trim());
        }

        return list.ToArray();
    }

    private AdverbPhrase PickPhrase()
    {
        List<AdverbPhrase> pool = (customPhrases != null && customPhrases.Count > 0)
            ? customPhrases
            : DefaultPhrases;

        if (_phraseBag.Count == 0)
        {
            for (int i = 0; i < pool.Count; i++) _phraseBag.Add(i);
            Shuffle(_phraseBag);
        }

        int index = _phraseBag[_phraseBag.Count - 1];
        _phraseBag.RemoveAt(_phraseBag.Count - 1);
        return pool[index % pool.Count];
    }

    private static void Shuffle<T>(IList<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = UnityEngine.Random.Range(0, i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private static AdverbPhrase P(string sentence, string correct, params string[] options) =>
        new AdverbPhrase { sentence = sentence, correctAnswer = correct, options = options };

    private static readonly List<AdverbPhrase> DefaultPhrases = new List<AdverbPhrase>
    {
        P("She sings ___ every morning.",                     "beautifully", "beautifully", "beautiful", "beauty", "beautify"),
        P("He ran ___ to catch the bus.",                     "quickly",     "quickly", "quick", "quicker", "quickness"),
        P("The turtle moved ___ across the road.",            "slowly",      "slowly", "slow", "slower", "slowness"),
        P("He drives ___, so he never gets tickets.",         "carefully",   "carefully", "careful", "care", "careless"),
        P("She answered the question ___.",                   "correctly",   "correctly", "correct", "correction", "correctness"),
        P("It rained ___ all night.",                         "heavily",     "heavily", "heavy", "heavier", "heaviness"),
        P("The test was ___ difficult.",                      "incredibly",  "incredibly", "incredible", "incredibility", "incredibles"),
        P("He spoke so ___ that nobody could hear him.",      "quietly",     "quietly", "quiet", "quieter", "quietness"),
        P("Please close the door ___.",                       "gently",      "gently", "gentle", "gentleness", "gentler"),
        P("She works ___ and always finishes on time.",       "efficiently", "efficiently", "efficient", "efficiency", "efficiencies"),
        P("I have ___ been to Japan, so I'm excited to go.",  "never",       "never", "ever", "nowhere", "none"),
        P("They are ___ tired after the long trip.",          "extremely",   "extremely", "extreme", "extremity", "extremes"),
    };
}