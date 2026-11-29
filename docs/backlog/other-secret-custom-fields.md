# Backlog: custom fields on Other secrets

**Raised:** 2026-11-29, by the maintainer, while making **Other** show everything a secret holds.
**Status:** not started.

## The aim

Let the user add their own fields to an **Other** secret: for example a bank card's PIN, a router's admin page and
Wi-Fi key, or a door code. Each field has a name the user chooses, a kind (plain text, a hidden secret value, or several
lines), and a value. Fields can be renamed, reordered and removed.

## Where things stand

- **Other** (`SecretType.None`) shows its own fields (name, description, tags, comments) and every other value the
  secret holds: those of the other kinds (a login's user name and password after switching to Other), then any no kind
  defines.
- A value no kind defines comes from a kind since removed: an unknown stored type reads as Other
  (`Secret.SecretType`, `CastSecretToCorrectType`). It is shown under its stored key, treated as a secret value
  (hidden until shown, cleared from the clipboard), and saved exactly as entered (`SecretField.IsUnknown`).
- Values are never lost when the type changes: the editor keeps every value (`SecretEditorViewModel.values`) and saves
  them all.
- A secret is one encrypted JSON file holding the `Secret.Data` dictionary (string to string), so new fields need no
  change to the file format.

## Proposed design

### Storage

Keep custom fields in `Data`, as everything else is, but not keyed by the user's name for them:

- **`CustomFields`**: a JSON array, stored as one string value, listing the fields in order:
  `[{ "Id": "<guid>", "Name": "PIN", "Kind": "Secret" }, ...]`.
- **`Custom.<id>`**: each field's value.

Why not key the value by its name (`"PIN": "1234"`):

- A name could clash with a built-in field (`Password`) or a value clypse keeps (`Id`, `SecretType`).
- Renaming would mean moving the value to a new key.
- There would be nowhere to keep the field's kind or order.

The key names are inside the encrypted file, so the user's field names never appear in a file path.

### The editor

- **Other only:** an **Add field** button under the fields shown. It asks for a name and a kind (Text, Secret,
  Multi-line text), then adds the empty field.
- **Each custom field:** its value edited like a built-in field of that kind (Secret: hidden with show, copy and the
  password generator; copy clears the clipboard after a while).
- **A small menu per field:** Rename, Move up, Move down, Remove. Removing asks first: it is the one way a value is
  deliberately deleted.
- **Names:** required, unique within the secret (ignoring case), and a sensible maximum length. Shown as user content
  (`data-user-content`), like the unknown values today.
- **Order:** custom fields after Other's other values, before tags and comments.
- **Switching type:** custom fields are kept, like every other value, and are back when Other is picked again.

### The rest of the app

- **Copy toast:** names the custom field (the copy service already uses the stored name when there is no text for it;
  it would need the field's own name rather than `Custom.<id>`).
- **Search:** decide whether the vault's search matches custom field names and plain text values (never secret ones).
- **Vault report:** decide whether Secret-kind custom fields are checked as passwords (weak, reused, old).
- **Import and export:** clypse's own JSON format carries `Data` as it is, so custom fields round-trip. CSV import
  doesn't create them.
- **History:** past versions show their custom fields read only, as they do now for unknown values.

### Values from removed kinds

These stay as they are now: shown under their stored key, as secret values. A possible extra is a **Keep as a custom
field** action that moves one into `CustomFields`, with its key as the name.

## To decide first

1. Custom fields on **Other only** (as asked), or on every type?
2. Search and the report: should they include custom fields (point above)?
3. Is a menu per field the right shape on a phone, or should rename and remove sit in an edit mode for the whole list?

## Work

- `Clypse.Core`: a model for the field list (read and write `CustomFields`), with unit tests. No cryptography or AWS.
- `SecretEditorViewModel`: custom fields in `Fields`, add, rename, move, remove, validation, unsaved-change tracking.
  Unit tests in `Given…_When…_Then…` form.
- `SecretEditorDialog`: the button, the per-field menu, the add and rename prompts. All text from `ClypseText.resx`.
- UI tests: add a field of each kind, rename, reorder, remove, switch type and back, and the pseudo-localisation test
  with a custom field shown.
- `CHANGELOG.md`, under Unreleased.

## Done when

- A custom field of each kind can be added to an Other secret, edited, renamed, reordered and removed, and survives
  saving, reopening, switching type and back, and sync to another device.
- The user's field names appear only inside the encrypted secret file.
