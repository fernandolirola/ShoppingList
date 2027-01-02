using System;
using EFT.Hideout;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ShoppingList.Client;

/// <summary>A copy of the area window's Close button, placed left of it, that opens the list for that area.</summary>
internal sealed class AreaButton
{
    private const float IconSize = 18, Gap = 6, Padding = 5;

    private RectTransform? _close;
    private RectTransform? _rect;
    private TextMeshProUGUI? _label;
    private bool _failed;

    public bool Exists => _rect != null;

    public void Sync(AreaScreenSubstrate screen, bool visible, string text, Action onClick)
    {
        if (_failed)
        {
            return;
        }

        try
        {
            if (_rect == null)
            {
                Create(screen, onClick);
            }

            _rect!.gameObject.SetActive(visible);
            if (!visible)
            {
                return;
            }

            if (_label!.text != text)
            {
                _label.text = text;
                float width = Mathf.Ceil(_label.GetPreferredValues(text).x);
                _label.rectTransform.sizeDelta = new Vector2(width, _close!.rect.height);
                _rect.sizeDelta = new Vector2(Padding + IconSize + Gap + width + Padding, _close.rect.height);
            }

            _rect.anchoredPosition = new Vector2(_close!.anchoredPosition.x - _close.rect.width - 10, _close.anchoredPosition.y);
        }
        catch (Exception ex)
        {
            _failed = true;
            // The fallback button only shows when this one does not exist
            if (_rect != null) UnityEngine.Object.Destroy(_rect.gameObject);
            _rect = null;
            Plugin.LogSource.LogError($"Area button not added, using the fallback button: {ex}");
        }
    }

    private void Create(AreaScreenSubstrate screen, Action onClick)
    {
        var close = screen._closeButton;
        _close = (RectTransform)close.transform;
        var copy = UnityEngine.Object.Instantiate(close.gameObject, close.transform.parent, false);
        copy.name = "ShoppingListAreaButton";
        _rect = (RectTransform)copy.transform;
        // The Close button is only a red X, without text or a layout group, so the icon and label are our own
        for (int i = copy.transform.childCount - 1; i >= 0; i--)
        {
            UnityEngine.Object.DestroyImmediate(copy.transform.GetChild(i).gameObject);
        }

        var cart = AddChild("Cart", Padding);
        cart.sizeDelta = new Vector2(IconSize, IconSize);
        var cartImage = cart.gameObject.AddComponent<Image>();
        cartImage.sprite = ToolbarButton.CartSprite();
        cartImage.color = Ui.Orange;
        cartImage.preserveAspect = true;

        var font = screen.GetComponentInChildren<TextMeshProUGUI>(true).font;
        _label = AddChild("Label", Padding + IconSize + Gap).gameObject.AddComponent<TextMeshProUGUI>();
        _label.font = font;
        _label.fontSize = 15;
        _label.enableWordWrapping = false;
        _label.alignment = TextAlignmentOptions.Left;

        // The copy keeps the game's click wiring, so it is replaced with a button of our own
        var button = copy.GetComponent<Button>();
        UnityEngine.Object.DestroyImmediate(button);
        button = copy.AddComponent<Button>();
        button.transition = Selectable.Transition.None;
        button.onClick.AddListener(onClick);
        // Raycasts need a Graphic on the object that holds the click handler
        if (copy.GetComponent<Graphic>() == null)
        {
            copy.AddComponent<Image>().color = new Color(0, 0, 0, 0);
        }

        foreach (var graphic in copy.GetComponentsInChildren<Graphic>(true))
        {
            graphic.raycastTarget = graphic.gameObject == copy;
        }

        Plugin.LogSource.LogInfo("Area button added");
    }

    // Anchored to the middle of the button's left edge
    private RectTransform AddChild(string name, float x)
    {
        var child = new GameObject(name).AddComponent<RectTransform>();
        child.SetParent(_rect, false);
        child.anchorMin = child.anchorMax = child.pivot = new Vector2(0, 0.5f);
        child.anchoredPosition = new Vector2(x, 0);
        return child;
    }
}
