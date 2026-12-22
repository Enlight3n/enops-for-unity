---
name: gameobject-ops
description: Declarative XML <Create> and <Patch> operations, single-line OpsEngine.Set, type schema introspection, and TargetUri addressing across Unity Prefab assets, live Scenes, PrefabStage, PlayMode, Importers, and ProjectSettings.
---
# GameObjectOps XML & TargetUri Reference

## TargetUri Examples
- Prefab / Asset: `Assets/UI/HUD.prefab`, `asset:Assets/UI/HUD.prefab#Header/Title#Image`
- Built-in Unity Resource: `builtin:UISprite`, `builtin:Default-Material`, `builtin:Cube`, `builtin:LegacyRuntime.ttf`
- Live Scene: `scene:/` (scene root), `scene:/Canvas/HUD`, `scene:MainScene/World/Player`
- Open PrefabStage: `stage:/Root/Button`
- PlayMode Runtime: `play:/DontDestroyOnLoad/AudioManager`
- Importer / Settings: `importer:Assets/UI/bg.png`, `settings:time`, `settings:physics`

## Create & Prefab Variant Example
Add `base="Assets/UI/BaseWindow.prefab"` on `<Create>` to create a linked Unity Prefab Variant. Both `$id` and `@id` symbolic references are supported.
```xml
<Create>
  <Node id="panel" name="LoginPanel" anchor="stretch" padding="16,16,16,16">
    <Component type="UnityEngine.UI.Image" m_Sprite="builtin:Background" m_Color="#1A2230EE" />
    <Node id="btn" name="SubmitButton">
      <RectTransform preset="bottom-right" pos="-24,24" width="220" height="56" />
      <Component type="UnityEngine.UI.Image" m_Sprite="builtin:UISprite" m_Color="#2E7DFF" />
      <Component type="UnityEngine.UI.Button" m_TargetGraphic="@btn#Image" />
    </Node>
    <Use prefab="Assets/UI/Common/CloseButton.prefab" name="BtnClose" anchor="top-right" pos="-20,-20" />
  </Node>
</Create>
```

## Patch & Polymorphic `[SerializeReference]` Example
- `RectTransform` presets (16): `stretch`, `center`, `top`, `bottom`, `left`, `right`, `top-left`, `top-right`, `bottom-left`, `bottom-right`, `top-stretch`, `bottom-stretch`, `left-stretch`, `right-stretch`, `h-stretch`, `v-stretch` (+ `padding="l,b,r,t"`, `size="w,h"`, `width`, `height`, `pivot`).
- `LayerMask`: `"Default|UI"`, `"Everything"`, `"Nothing"`, or integer mask.
```xml
<Patch>
  <Set target="SubmitButton#Image" m_Color="#38B26F" />
  <Add target="SubmitButton">
    <Component type="MyGame.ActionTrigger">
      <_action refType="MyGame.OpenUrlAction" _url="https://example.com" />
    </Component>
  </Add>
  <Rename target="BtnClose" name="HeaderCloseBtn" />
  <Move target="HeaderCloseBtn" parent="." index="0" />
  <Remove target="OldPlaceholder" />
</Patch>
```

## C# Consumer Guard (`ENLIGHTEN_ENOPS`)
When calling `using GameObjectOps;` (`OpsEngine.Apply` / `Set` / `InstantiateFile`) from project or framework C# scripts, add `"versionDefines": [{ "name": "com.enlighten.enops", "expression": "", "define": "ENLIGHTEN_ENOPS" }]` and reference `"Enlighten.GameObjectOps.Editor"` (`GUID:d76a1f4b886dbf14fbf6bd1e596bdc3f`) on the consumer Editor `.asmdef`, then either add `"defineConstraints": ["ENLIGHTEN_ENOPS"]` (dedicated adapter `.asmdef`) or wrap `using GameObjectOps;` and call sites in `#if ENLIGHTEN_ENOPS ... #endif`. Never write `ENLIGHTEN_ENOPS` into `ProjectSettings.asset`.
