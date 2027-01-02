# Line.Framework

A community-driven open-source C# game framework.

## Overview

Line.Framework is a custom game framework built with .NET.

The goal is to provide a modular foundation for rhythm games and interactive applications.

## Features

- Cross-platform window system (SDL3)
- Graphics abstraction layer
- Veldrid and SDL3 GPU backends
- Virtual GPU devices (shared context, per-owner resource lifecycle, per-submission fences)
- Container-based UI system (`UIContainer`)
  - layout pipelines, content caching, geometry clipping
  - multi-level clipping with convex-polygon intersection
  - `ShaderContainer`: subtree rendered through custom vertex/fragment shaders
    into an offscreen material (material UBOs, configurable buffer count)
  - `UIWindow`: nested windows with their own swapchain, event forwarding,
    focus routing and independent `EntryHandle` lifetime
  - gesture-aware `UIInput`: click-to-focus, drag-to-pan, mouse drag-select,
    touch long-press drag-select, inertial scrolling
  - `InertialValue`: stopwatch-driven scalar inertia, independent of update rate
- Input handling (keyboard, mouse, touch, text input / IME)
- Audio system (in development)
- Thread-safe core and DepthScope state: shared collections, UI tree, scene graph,
  input managers and virtual backends are synchronized for cross-thread use

## Architecture

Application
|
Line.Framework
|
+ Graphics        (abstraction, virtual devices)
+ UI              (containers, layout, clipping)
+ IO              (window, input, events)
+ Audio

Line.Framework.Default
|
+ Graphics        (Veldrid / SDL3 backends)
+ UIWidgets       (Shapes, text, input, shader containers, nested windows)
+ App             (application/module infrastructure)

## Status

Active development.

Current roadmap:

- [x] Window system
- [x] Graphics abstraction
- [x] UI rewrite (container-based UI system)
- [x] Audio rewrite

2027 H1 roadmap ([docs/roadmap-2027h1.md](docs/roadmap-2027h1.md)):

- [x] Audio: streaming buffer auto-unload
- [x] Audio: reverb / compressor / EQ / pitch plugins
- [x] Video: decoding (FFmpeg backend, `IVideoChannel` / `IVideo` / `VideoPlayer`, multi audio track)
- [x] Audio: built-in miniaudio native libraries (10 platforms)
- [x] Text: complex text shaping (bidi, line-break opportunities) and rich text
- [x] Input: gamepad / joystick / MIDI / tablet / pen events
- [x] Graphics: `FilterContainer` (GPU texture filters + UI container, see `docs/filter.md`)
- [x] Localization: get string for a specific language

## Build

```bash
dotnet build
```
