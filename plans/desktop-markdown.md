---
description: Compose and edit Markdown messages in Desktop, preserving the source and sending Matrix-compatible HTML.
status: active
---

# Markdown in Desktop

I want to paste a code sample into chat, wrap it in backticks and have other Matrix clients display it correctly. Support common Markdown in ordinary messages, replies, threads and edits. Local echo should look the same as the message returned by sync.

## Where to resume

Research is done. No Markdown dependency or implementation has been added. Start with a Desktop formatter test for the example below. See [formatting notes](../notes/message-formatting.md) for Matrix v1.20, Element Web and the Stoll bot.

````markdown
Try `dotnet run` and look for **this**:

```csharp
if (count < 3)
    Console.WriteLine("A & B");
```
````

Keep the typed Markdown in `body` so editing reopens the source. Send escaped HTML in `formatted_body` through the SDK's existing `html` parameter. Expect inline `<code>`, `<strong>` and a `<pre><code class="language-csharp">` block with indentation intact. Following Element Web and CommonMark, matching triple backticks around text on the same line produce inline code. A block starts on the next line. The language is optional. Desktop already displays both forms; syntax highlighting is separate.

## Decisions

- Start with Markdig in `RSMatrix.Desktop` only. Keep conversion independent of Avalonia. Leave the SDK API and dependencies unchanged. If substantial Matrix-specific logic proves reusable, revisit a helper for bot authors. Otherwise an SDK documentation example may suffice.
- Use Markdig's CommonMark parser for code, emphasis, strong text, links, quotes, headings and lists. Try `DisableHtml()`, `UseSoftlineBreakAsHardlineBreak()` and `UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)`. Verify actual output before adding custom handling. Avoid enabling unrelated extensions.
- Keep ordinary messages plain when formatting adds nothing. Decide from parsed content instead of guessing with a regex. Keep plain incoming messages literal. Preserve chat line breaks and existing bare URL behavior.
- Only emit Matrix-supported HTML. Escape raw HTML and review allowed link schemes and image sources separately. Markdown images must not turn into external image loads. Keep code literal, including URLs and mention-like text.
- Respect Desktop's explicitly selected mention ranges. Treat display names as literal text even when they contain Markdown characters. Keep HTML links and `m.mentions` consistent and exclude mentions inside code. Stoll's `[[canonicalName]]` convention belongs to that bot.

## Implementation

- [ ] Add Markdig to Desktop and tests through the Desktop project reference. Stoll uses 1.8.0. Include the matching [BSD-2-Clause notice](https://github.com/xoofx/markdig/blob/cb5bff386939a02c506417748a911e92a929890f/license.txt) in Desktop packaging. The package declares its license without shipping the text. Follow [dependency review](../packaging/licenses/README.md), including `packaging/notices.py` and the reviewed inventory. Verify the SDK package still only depends on Bouncy Castle.
- [ ] In `src/RSMatrix.Desktop/Content`, format normalized text and tracked mentions once. Inspect `MentionText.Normalize`, `ToHtml`, `ToDocument` and `UserIds`. Reuse `MatrixHtmlParser.Parse` for formatted local echo and `PlainTextParser.Parse` otherwise. Check whitespace before changing existing mention behavior.
- [ ] Use the same result in both send and edit paths in `ViewModels/ConversationViewModel.cs`. `StartEdit` reads `message.Body`. Preserve reply and thread metadata. Check how existing mention links survive editing.
- [ ] Extend Desktop tests alongside `MentionTests` and `MatrixHtmlParserTests`. Cover the example, plain text, multiline chat, same-line backticks, nested formatting, literal HTML, unsafe links and images, mentions around and inside code, and editing formatted text back to plain. Verify local echo and synced rendering agree. Run `make test-desktop`.
- [ ] Check a round trip with two local accounts and, if available, Element. Update Desktop documentation and changelog.

## Questions for later

Element enables Markdown by default and offers a setting to disable it. Decide whether Desktop needs an opt-out after trying ordinary chat and pasted text. A toolbar, live preview and formatting of attachment captions are outside the first pass.
