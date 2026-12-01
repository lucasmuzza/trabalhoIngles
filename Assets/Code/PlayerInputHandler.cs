using System;
using UnityEngine;
using UnityEngine.InputSystem;

public class PlayerInputHandler : MonoBehaviour
{
    public static PlayerInputHandler Instance { get; private set; }

    public Vector2 consoleNagivateInput;

    [Header("Input Config")]
    [SerializeField] private float movementDeadzone = 0.15f;
    [SerializeField] private PlayerInput playerInput;

    [Header("Debugging")]
    [SerializeField] private bool showDebugLogs = true;

    public event Action OnPausePressed;

    public event Action OnReturnPressed;
    public event Action OnConfirmPressed;

    // Console Actions
    public event Action<bool> OnConsoleToggle;
    public event Action OnConsoleConfirm;
    public event Action OnConsoleClosed;

    // Typing Actions (duel)
    public event Action<char> OnCharTyped;     // a letter was typed
    public event Action OnBackspacePressed;    // delete last letter
    public event Action OnTypeSubmitPressed;   // Enter

    private bool isConsoleOpen;
    private bool isTypingEnabled;
    private Keyboard subscribedKeyboard;

    // ------------------------------------------------------------ TYPING
    /// <summary>
    /// Turns letter capture on/off. While enabled, every character the player
    /// types is forwarded through OnCharTyped (letters only).
    /// </summary>
    public void SetTypingEnabled(bool enabled)
    {
        if (isTypingEnabled == enabled)
            return;

        isTypingEnabled = enabled;

        if (enabled)
        {
            subscribedKeyboard = Keyboard.current;
            if (subscribedKeyboard != null)
                subscribedKeyboard.onTextInput += HandleTextInput;
        }
        else if (subscribedKeyboard != null)
        {
            subscribedKeyboard.onTextInput -= HandleTextInput;
            subscribedKeyboard = null;
        }

        if (showDebugLogs)
            Debug.Log($"[PlayerInputHandler] Typing enabled: {enabled}");
    }

    // The Input System can't give us characters through an InputAction,
    // so letters come from Keyboard.onTextInput (also handles layouts/accents).
    private void HandleTextInput(char c)
    {
        if (!isTypingEnabled || !char.IsLetter(c))
            return;

        OnCharTyped?.Invoke(c);
    }

    // Bind these two to actions in the Gameplay map (see notes).
    public void HandleBackspace(InputAction.CallbackContext context)
    {
        if (isTypingEnabled && context.performed)
            OnBackspacePressed?.Invoke();
    }

    public void HandleTypeSubmit(InputAction.CallbackContext context)
    {
        if (isTypingEnabled && context.performed)
            OnTypeSubmitPressed?.Invoke();
    }

    // ------------------------------------------------------ ACTION MAPS
    public void SwitchToUI()
    {
        if (playerInput != null)
            playerInput.SwitchCurrentActionMap("UI");
    }

    public void SwitchToGameplay()
    {
        if (playerInput != null)
            playerInput.SwitchCurrentActionMap("Gameplay");
    }

    public void SwitchToConsole()
    {
        if (playerInput == null)
            return;

        playerInput.SwitchCurrentActionMap("Console");
    }

    public void HandleReturn(InputAction.CallbackContext context)
    {
        if (context.performed)
            OnReturnPressed?.Invoke();
    }

    public void HandlePause(InputAction.CallbackContext context)
    {
        if (context.performed)
            OnPausePressed?.Invoke();
    }

    public void OnConsoleNavigateInput(
        InputAction.CallbackContext context)
    {
        if (context.performed)
            consoleNagivateInput = context.ReadValue<Vector2>();
    }

    public void OnConsoleToggleInput(
        InputAction.CallbackContext context)
    {
        if (context.performed)
        {
            isConsoleOpen = !isConsoleOpen;
            OnConsoleToggle?.Invoke(isConsoleOpen);
        }
    }

    public void OnConsoleConfirmInput(
        InputAction.CallbackContext context)
    {
        if (context.performed)
            OnConsoleConfirm?.Invoke();
    }

    public void OnConsoleCloseInput(
        InputAction.CallbackContext context)
    {
        if (context.performed)
            OnConsoleClosed?.Invoke();
    }

    private void Awake()
    {
        if (Instance == null)
        {
            Instance = this;
        }
        else
        {
            Destroy(gameObject);
            return;
        }

        if (playerInput == null)
            playerInput = GetComponent<PlayerInput>();
    }

    private void OnDisable()
    {
        SetTypingEnabled(false);
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }
}