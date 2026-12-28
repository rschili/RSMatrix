---
description: Compose and edit Markdown messages in Desktop, preserving the source and sending Matrix-compatible HTML.
status: completed
---

# Markdown in Desktop

Desktop formats ordinary messages, replies, thread messages and edits. See the [formatting notes](../../notes/message-formatting.md) for Matrix and Element Web behavior.

## Delivered

- `MessageFormatter` keeps the normalized Markdown in `body` for edits. It sends `formatted_body` through the existing SDK when the message uses formatting or mentions. Plain incoming messages stay literal.
- Markdig handles code spans, fenced blocks with an optional language, emphasis, strong text, strikethrough, links, headings, quotes, lists and horizontal rules. Matching triple backticks on a single line mean inline code. Line breaks in chat stay visible.
- Desktop escapes raw HTML, limits link schemes and uses image descriptions. Selected names stay literal. Code samples never generate mention notifications. When editing after sync, Desktop restores names it can match unambiguously to the original mention IDs and links.
- Local echo and incoming messages share the Matrix HTML and plain text parsers. Room and reply previews read visible text from the parsed document up to the preview limit. Filters still match the original body.
- Markdig and its BSD-2-Clause notice ship with Desktop only.

## Verification

Desktop tests cover formatting, link and image handling, mentions, local echo, replies and edits back to plain text. A two-account check on local Synapse verified a threaded reply with code and a mention, then a plain-text edit. Element Web was checked against its source only.

A toolbar, live preview, syntax highlighting, attachment captions and a Markdown opt-out remain outside this scope.
