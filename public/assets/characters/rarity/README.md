# Rarity source rig

This native WPF character uses vector layers exported from the local `mlp209_178_1` XFL source. The selected base is frame 100 of `~RY*Character`, where Rarity stands on four legs. The original 600×600 centered coordinates and source layer order are retained in standalone SVGs; the `source-map.json` file records the layer-to-node mapping.

The WPF app loads this folder directly. The FLA/XFL source and the temporary conversion utility are not runtime dependencies. The rig separates the body, neck, head, four legs, tail, both mane layers, and the source head's two blink layers. Behavior drives a soft breathing cycle, nearby-pointer head tracking, occasional head motion, the source-authored leg gait and eyelid blink, and interaction gestures.

Directional idle poses are assembled from the supplied SVGs under `animations/idle/`: `2.svg` faces right and `mlp209_178_1.svg` faces left. The renderer selects the pose matching the last facing direction. The SVG stage groups are split into layers so the torso and neck breathe while the tail and mane sway gently.

The transparent frame sequences in `animations/` were exported from `RY*FrontLeg_3-4`, `RY*FrontLeg_3-4rear`, `RY*HindLeg_3-4`, `RY*HindLeg_3-4rear`, `RY*Blink_3-4`, and `RY*Blink_3-4rear` in the local Animate library. The leg poses are held at 8 fps for a slower, clearer step. The blink symbol contains several labeled expressions, so the renderer selects its normal, half-lid, squinty, closed, and normal key poses instead of playing the start of the entire expression timeline as if it were a blink. Their positions and diagonal phase offsets are recorded in `character.json`.

The original character frame places the head toward the front side of the torso. The reconstructed rig preserves that: the neck is shifted 24 px toward the front, and the head and rear mane are shifted another 76 px; the head pivot lands back on the neck joint. When Rarity walks right, the assembled source rig is mirrored as a whole. Head tracking stays gentle so the head remains visually connected to the neck while the pupils do most of the cursor following.

The source art is split into complete original SVG groups so masks and overlaps render as in the source. The face itself remains a single source group; detailed pupil-only tracking and distinct mouth expressions are not yet separated.

## User-authored walk

`animations/walk_new_folder/manifest.json` contains the 24-frame, 24 fps walk exported from the supplied Animate scene. Its source canvas is expanded to 864×1000 so the lower legs remain visible; every layer keeps the same stage origin. The manifest maps each frame to four independently changing leg layers and to the static shadow, body, tail, neck, head, and mane layers. Its scale and offsets place the walk at the same center as the idle poses, and its mirror axis keeps that center fixed when Rarity turns. Desktop movement remains driven by the behavior runtime.

Tail and mane layers use the runtime's subtle procedural motion while the authored leg cycle plays. The supplied export keeps pupils grouped with the head, so they follow the scene as a unit during walking; the existing idle head-tracking behavior remains unchanged. To make pupil tracking independent during this walk, export pupils as a separate transparent Animate layer in a future pass. Keep the original stage dimensions and frame numbering when exporting more walks or changing expressions.
