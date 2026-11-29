using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// Manages in-game HUD visibility.
/// The ESC pause menu (PauseUI) lives on this same GameObject — bootstrapped
/// here in Awake because the component was never added to the scene object
/// (ESC did nothing: the script existed but no instance ran).
/// </summary>
public class HudUI : MonoBehaviour
{
    private VisualElement _root;

    private void Awake()
    {
        // BOOTSTRAP: guarantee a PauseUI instance exists on this GameObject.
        // It reads the same UIDocument (HudTemplate with pause-panel) and owns
        // the ESC toggle, sensitivity slider and [ ] hotkeys.
        if (GetComponent<PauseUI>() == null)
            gameObject.AddComponent<PauseUI>();
    }

    private void Start()
    {
        _root = GetComponent<UIDocument>().rootVisualElement;
        _root.style.display = DisplayStyle.None;
        GameManager.OnGameStarted += Show;
    }

    private void OnDestroy() => GameManager.OnGameStarted -= Show;

    private void Show() => _root.style.display = DisplayStyle.Flex;
}
