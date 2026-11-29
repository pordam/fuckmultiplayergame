using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

// Editor setup for the Crumb Rumble title screen: fixes the logo's texture
// import (Default -> Sprite) and builds the TitleScreen object in one click.
static class TitleScreenSetup
{
    [MenuItem("Tools/Crumb Rumble/Create Title Screen")]
    static void CreateTitleScreen()
    {
        // 1. logo.png must be imported as a Sprite for a UI Image to use it
        const string logoPath = "Assets/Sprites/logo.png";
        var importer = AssetImporter.GetAtPath(logoPath) as TextureImporter;
        if (importer == null)
        {
            Debug.LogError($"TitleScreenSetup: {logoPath} not found -- put the logo there or fix the path.");
            return;
        }
        bool changed = false;
        if (importer.textureType != TextureImporterType.Sprite || importer.spriteImportMode != SpriteImportMode.Single)
        {
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;   // Multiple mode = no single Sprite asset exists to assign
            importer.alphaIsTransparency = true;
            importer.mipmapEnabled = false;   // UI: no mipmaps (crisper + no bleed)
            importer.SaveAndReimport();
            changed = true;
        }

        // 2. build (or reuse) the TitleScreen object in the active scene
        var existing = Object.FindFirstObjectByType<TitleScreen>(FindObjectsInactive.Include);
        GameObject go;
        if (existing != null) go = existing.gameObject;
        else
        {
            go = new GameObject("TitleScreen");
            Undo.RegisterCreatedObjectUndo(go, "Create Title Screen");
        }
        var ts = go.GetComponent<TitleScreen>() ?? go.AddComponent<TitleScreen>();

        // 3. assign the logo sprite
        var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(logoPath);
        if (sprite == null) { Debug.LogError("TitleScreenSetup: logo imported but no Sprite found."); return; }
        var so = new SerializedObject(ts);
        so.FindProperty("logoSprite").objectReferenceValue = sprite;
        so.ApplyModifiedProperties();

        Undo.RegisterCreatedObjectUndo(go, "Create Title Screen");
        Selection.activeGameObject = go;
        Debug.Log($"TitleScreen created/updated{(changed ? " (logo.png reimported as Sprite)" : "")}. Press Play to see the tilt.");
    }
}
