# Fari

This is a native macOS app for dictation and transcription of speech from audio and video. Its primary controls are the file queue and a configurable shortcut for use from other apps. Settings are available from the main window and app menu.

## Recording

The recording panel distinguishes microphone setup, active capture, deferred recognition, saving and styling. The elapsed timer starts on microphone readiness. Escape stops capture without pasting and keeps the result in history.

The recording panel initially appears near the bottom of the display where dictation began. It can be moved during recording and remembers the chosen position. It keeps focus in the target application. The source control accepts mouse input while the recording is in progress. Its waveform reflects microphone amplitude. Committed words have higher contrast than words the recognizer may revise. The view follows new words as the sentence grows.

The original Glong sprite listens alongside the waveform. Motion follows the recording state. The waveform settles when the input gets quiet. The panel respects Reduce Motion and Reduce Transparency. On macOS 26 and later, its surface and status control use native Liquid Glass. Earlier releases use macOS materials.

## Files and settings

The studio follows the system appearance. Controls share a muted teal accent, compact semibold headings and warm neutral surfaces. The history list sits directly on the window background with a separate reading and playback surface. The light theme uses warm paper and the dark theme uses graphite. The main window keeps a single accent on the primary action and a draggable glass page switcher. On macOS 26 and later, controls use native interactive Liquid Glass. Their hit areas stay in place while the surface follows the pointer and springs back on release. The waveform on the empty file page is an interactive dot field. It reacts locally to the pointer, gathers on a hold and sends out a ripple when released. Idle and Reduce Motion states keep it still.

Dropping one or more files adds them to a persistent local queue. A file keeps its model and its place on restart. The waveform shows the available audio envelope and actual read progress. Dragging inspects the timestamp and moves Glong. Finished items can be copied or exported, individually or together. History holds text from dictation, imports and local MCP calls.

Source and model pickers in the header are available on all three pages. The status and Dock menus also list sources and models. The source picker controls microphones, selected running applications and system audio. Settings group the input device, gain slider, live meter, model storage, shortcut, activation mode and app placement. Each recognizer selects its language automatically. A system default device follows the current Mac input. A user-selected device uses a stable Core Audio identifier. The Dock and menu bar entries are both visible on a new install. Either can be used on its own.

The history tab shows completed transcripts from dictation, files and MCP. A searchable list opens the full text with its date, source and model. Live dictation audio stays in private WAV files outside SQLite. History and Settings share a three-way storage preference. Temporary audio is removed only after successful transcription, persistent recordings have a player and WAV export, and text-only sessions have no recoverable sound. An interrupted or deferred recording shows the available draft and a retry menu until recognition succeeds. Background results never paste into a new target.

## Text styles

Text styles are optional. The dictation settings open a sheet with the current style, personal rules and the local editor download. While the editor is working, the recording panel keeps the recognized words visible and offers immediate insertion of the original. File and history details keep the original and the latest styled text together. Copy and export follow the version the user is viewing.

## Insertion

The destination is captured when recording stops, so switching tabs while speaking is supported. If focus moves during recognition or editing, Fari offers a clipboard fallback. A secure target or a conflicting clipboard change leaves the result available in the app. The utility retains the last dictation in memory for manual copying. After a successful paste it restores the prior clipboard when the user has left it alone.

## References

The recording interaction takes inspiration from Telegram Dictator and Superwhisper. The app uses its own layout, waveform and implementation. The engine is the [tinyASR project](https://github.com/dkaraush/tinyasr).
