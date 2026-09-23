# Native Settings navigation

The native Settings surface is organized around six user-facing areas: Dictation, Models, Vocabulary, Integrations, Privacy, and Advanced. Every area remains expanded by default. Search results are navigation links within the same page; they expand, bring into view, and programmatically focus an existing section without changing any setting.

## Search boundary

Settings search uses a fixed application-authored catalogue containing only each section title, description, and approved keywords. It does not inspect or retain transcripts, file paths, license codes, microphone names, configured values, history, diagnostics, devices, or other user data. Search is local and synchronous, with no files, network, telemetry, cache, index, timers, or background work.

Queries are limited to 128 UTF-16 code units. Empty or whitespace-only queries hide the result presentation in the UI. For nonblank queries, every whitespace-separated token must match authored metadata for the same section using ordinal case-insensitive substring matching. Result counts and no-result text never echo the query.

## Existing ownership remains intact

The Settings page continues to use the established control names and handlers for microphones, shortcuts, runtime configuration, built-in CPU preview status, and offline-license operations. Models, Vocabulary, and Privacy buttons select their existing NavigationView items, so ordinary navigation and its data-operation redirect rules remain the authority. Optional integrations remain explicitly unavailable in this preview.

## Acceptance still required

The application build checks XAML and source integration only. Before release, the native UI still needs live acceptance on supported Windows configurations for keyboard traversal, focus placement after result activation, scroll positioning, screen-reader announcements and names, text scaling, high contrast, resizing, and visual spacing. No rendered or desktop-interaction verification is claimed by this change.
