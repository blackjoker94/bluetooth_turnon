---
name: "Connectify Fluent Dark"
description: "A WinForms-friendly Windows 11 Fluent Dark design system for the Connectify Bluetooth adapter and device manager utility."
---

## Overview

Connectify is a compact Windows 11 desktop hardware utility for managing Bluetooth adapters, paired peripherals, and live battery telemetry. Its aesthetic is **Refined Windows 11 Fluent Dark / Precision Hardware Utility** — calm, tactile, and legible, inspired by native Windows Quick Settings and modern audio/peripheral utilities without flashy gamer-neon or heavy glassmorphism.

Because the design translates 1:1 to Windows Forms GDI+ and Bunifu controls, all surfaces use solid dark hex layers with crisp 1px borders and subtle vertical tonal contrast.

### Do's and Don'ts
- **Do** use solid dark surfaces with 1px borders to separate hierarchy.
- **Do** use `tabular-nums` for battery percentages and device counts.
- **Do** pair status colors with clear labels, dots, or icons so color is never the sole signal.
- **Don't** use CSS `backdrop-filter` blur, heavy glassmorphism, or outer-glow drop shadows that bleed outside cards.
- **Don't** use pure `#000000` backgrounds or neon gradients.

## Colors

The palette anchors on a deep obsidian window canvas (`#0F1117`) with stepped slate-navy card surfaces and crisp 1px borders. Electric Cobalt (`#3B82F6`) signals active Bluetooth state, while Emerald (`#34D399`), Amber (`#FBBF24`), and Coral Red (`#F87171`) communicate connection health and battery thresholds.

```yaml
colors:
  desktop-backdrop: "#080A0E"
  window-border: "#2A2D3E"
  footer-bg: "#0C0E14"
  footer-border: "#1E2230"
  primary: "#3B82F6"
  on-primary: "#080A0E"
  primary-soft: "#1E3A5F"
  on-primary-soft: "#F1F5F9"
  primary-tint: "#172554"
  primary-text: "#60A5FA"
  auto-bg: "#1E293B"
  auto-text: "#93C5FD"
  emerald: "#34D399"
  amber: "#FBBF24"
  coral: "#F87171"
  danger-surface: "#1F151A"
  danger-border: "#7F1D1D"
  menu-surface: "#1A1E2C"
  menu-border: "#2F364E"
  dark:
    surface: "#0F1117"
    on-surface: "#F1F5F9"
    surface-elevated: "#171A24"
    border-elevated: "#252A3A"
    card-connected: "#1B1F2E"
    border-connected: "#2C354D"
    card-disconnected: "#141720"
    border-disconnected: "#1F2332"
    card-hover: "#212638"
    border-hover: "#3A4666"
    on-surface-variant: "#94A3B8"
    on-surface-muted: "#64748B"
```

## Typography

Connectify uses **Inter** as the closest Google Font equivalent to native Windows **Segoe UI**, paired with **JetBrains Mono** for the global keyboard shortcut badge (`Ctrl+Alt+B`). Hierarchy is compact and high-contrast for a 420px utility window.

```yaml
typography:
  headline-lg:
    fontFamily: "Inter"
    fontSize: 18px
    fontWeight: 700
    lineHeight: 24px
    letterSpacing: -0.01em
  title-sm:
    fontFamily: "Inter"
    fontSize: 13.5px
    fontWeight: 600
    lineHeight: 18px
    letterSpacing: 0px
  label-md:
    fontFamily: "Inter"
    fontSize: 12px
    fontWeight: 600
    lineHeight: 16px
    letterSpacing: 0px
  label-mono:
    fontFamily: "JetBrains Mono"
    fontSize: 12px
    fontWeight: 500
    lineHeight: 14px
    letterSpacing: 0.02em
  section-header:
    fontFamily: "Inter"
    fontSize: 12px
    fontWeight: 700
    lineHeight: 14px
    letterSpacing: 0.08em
  body-sm:
    fontFamily: "Inter"
    fontSize: 12px
    fontWeight: 400
    lineHeight: 16px
    letterSpacing: 0px
  caption-xs:
    fontFamily: "Inter"
    fontSize: 12px
    fontWeight: 400
    lineHeight: 14px
    letterSpacing: 0px
  badge-xs:
    fontFamily: "Inter"
    fontSize: 12px
    fontWeight: 700
    lineHeight: 12px
    letterSpacing: 0.04em
```

## Layout & Spacing

The utility is a fixed-width `420px × 660px` desktop window centered on a dark neutral desktop backdrop. Content uses `16px` outer horizontal padding (`gutter-md`), `10px` vertical gaps between device cards, and compact internal card padding (`12px`–`14px`).

```yaml
spacing:
  gutter-xs: 4px
  gutter-sm: 8px
  gutter-md: 16px
  gutter-lg: 24px
  card-gap: 10px
  card-pad: 12px
```

## Elevation & Depth

Depth is achieved strictly through **solid tonal surface stepping** and **crisp 1px borders** — never blur or heavy drop shadows. The desktop backdrop (`#080A0E`) frames the `#0F1117` window shell (`1px solid #2A2D3E`), which houses `#171A24` elevated header controls and `#1B1F2E` connected device cards.

## Shapes

Corners follow Windows 11 Fluent geometry: `12px` on the outer window frame and device cards, `14px` on the hero adapter card, and full pills (`9999px`) for status badges, action buttons, and the tactile toggle switch.

```yaml
rounded:
  sm: 6px
  DEFAULT: 8px
  md: 12px
  lg: 14px
  full: 9999px
```

## Motion & Micro-interaction

Interactions are crisp and immediate (`120ms` ease-out) to feel like a native desktop control. Toggle thumbs slide smoothly, and card hover states transition border and background colors cleanly without layout shift.

```yaml
motion:
  state-change:
    duration: 120ms
    delay: 0ms
    timingFunction: ease-out
  toggle-slide:
    duration: 160ms
    delay: 0ms
    timingFunction: cubic-bezier(0.2, 0, 0, 1)
```

## Voice & Content Strategy

Copy is concise, technical, and scannable:
- **Section headers**: Uppercase tracked (`PAIRED DEVICES`).
- **Status subtitles**: Dot-separated state and category (`Connected • Headphones`, `Disconnected • Smartphone`).
- **Action labels**: Short verb phrases (`+ Pair Device`, `Refresh`).
- **Empty/unavailable telemetry**: Omit battery readouts when a device does not report BLE battery service rather than showing `0%` or `N/A`.

## Components

Component implementations live as individual HTML sticker sheet files in
`components/`. Each file contains the canonical, styled HTML components with
`<!-- COMPONENT: name -->` comment markers. Read each file before use.

- **Badge** → `@components/badge.html` — `badge-numeric`, `badge-dot`
- **Button** → `@components/button.html` — `button-primary`, `button-icon`, `button-with-icon`
- **Card** → `@components/card.html` — `card-elevated`, `card-action`, `card-interactive`, `card-interactive-2`
- **Toggle** → `@components/toggle.html` — `toggle-standard`, `toggle-label`, `toggle-description`
