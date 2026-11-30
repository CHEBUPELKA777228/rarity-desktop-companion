# Animation Studio — current implementation

Open the studio by right-clicking Rarity and selecting **Animation Studio**, or press **Ctrl+Shift+A** while the character window is active. For a direct launch, start `Rarity.Desktop.exe --studio`.

## Import a whole-character sequence

1. Select a character in the upper-right list.
2. Enter a clip name, state, FPS, and loop setting in the properties panel.
3. Choose **Import frames** and select the PNG or SVG files together.
4. The studio sorts numbered filenames, checks that every frame has the same canvas size, and keeps the original frame bounds. PNG and SVG cannot be mixed in one clip.
5. Use the frame strip, timeline slider, previous/next frame, play, pause, and stop controls to inspect the clip. Choose its state from the list, change the name, FPS, or loop setting and save.

Choose **Test scene** to open a bounded preview of the character. Available imported clips appear as state buttons and play inside the scene. The built-in walk can also be tested there; movement turns at the scene edges. States without an animation are disabled.

The built-in **Walk** entry uses the project character assets directly. On the **Walk layers** tab, select a layer and drag it in the preview, edit its X/Y offset, or move it higher/lower in draw order. **Save layers** writes the new offsets and order to the Walk manifest in the project; FPS is saved with the character's walk settings. Imported whole-character sequences do not expose separate rig layers.

User imports are copied to `%LOCALAPPDATA%\Rarity\Characters\<character>\Animations\<clip-id>`. Built-in character resources are not overwritten. Each clip has an editable `manifest.json` and its own `frames` folder.

## Implemented foundation

The reusable frame player supports per-frame duration or FPS, loop, once, ping-pong, pause/resume, seek, stop, frame markers, playback speed, and priority/interruptibility arbitration. `BehaviorCore` can preempt an interruptible body action with a higher-priority action. The studio uses the same frame player and the existing Skia/SVG renderer.

This is the current studio increment. It imports and previews **whole-character** PNG/SVG sequences, edits playback metadata, provides a frame strip and state selection, and tests the built-in character and imported clips in a bounded scene. Layer-package assembly, character creation/export, state and transition authoring, effect profiles, undo/redo, and dedicated eye/blink editors are still to be implemented. The core can read frame markers, but the editor does not expose event editing.
