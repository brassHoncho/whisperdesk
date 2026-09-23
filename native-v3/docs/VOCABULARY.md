# Vocabulary profiles

WhisperDesk applies vocabulary entries as literal final-transcript replacements. They do not acoustically boost native streaming recognition.

## Entry editor

The Vocabulary page starts in **Add entry** mode. Enter both “When I say” and “Replace with”; submitted values are trimmed and whitespace-only values are refused.

- **Edit** loads the exact stored strings for that row and changes the primary action to **Save entry**. Saving updates only that row and cannot move it to another profile.
- **New entry** and **Cancel edit** clear the draft and return to Add mode without writing.
- **Delete** removes only the selected row.
- Changing profiles replaces the current entry draft and shows only rows whose profile exactly matches the selected name.

An entry write that commits but cannot refresh the visible list is reported as committed. Use a later profile/list refresh to see the current database state; WhisperDesk does not automatically resend the mutation.

## Profiles

The profile selector on Vocabulary and the selector on Dictate represent the same active profile. A user selection is saved immediately in the local native database under active_vocabulary_profile. On the next launch, WhisperDesk restores that exact value when it is an existing row profile or a safe, non-empty remembered profile.

Choose **New profile** to reveal the inline name editor. New names are trimmed once and must:

- contain non-whitespace text;
- use valid UTF-16;
- use at most 256 UTF-16 code units and 1,024 UTF-8 bytes; and
- contain no C0/C1 control characters, tab/newline characters, or Unicode line/paragraph separators.

Names are case-sensitive and are not normalized. Ordinary punctuation, emoji, and internal spaces are preserved. An exact existing name is refused.

Creating a profile selects and remembers an empty profile; it does not create a fake vocabulary row. Add an entry before switching profiles to keep that profile. Without a profile table, only the selected empty profile is guaranteed to survive restart, and an unselected empty profile with no rows may disappear from the catalog.

Historical row profile names are preserved exactly, including case, surrounding whitespace, and names longer than the limits for newly created names. Those narrower limits do not rename or invalidate old rows. A selected over-limit historical name is stored exactly, although the optional safe-settings export omits it under the existing export policy.

## Transfer behavior

Data transfer freezes new vocabulary mutations. A vocabulary write already admitted before the freeze is awaited through its database work, list refresh, and outcome before import/export proceeds. Native export includes the remembered profile only when Settings is selected and the stored value meets the safe-setting bounds. Legacy import preserves vocabulary row profile strings but intentionally does not import profile settings. Native JSON re-import is not supported.

Changing vocabulary entries after recording starts affects a later recording only. An active recording uses the profile and read-only vocabulary snapshot captured when that recording request began.
