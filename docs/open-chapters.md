# Open Chapters for Chrome

This local preview collects text that you can already read on FreeWebNovel. It does not open chapters for you or complete site checks. Use it for material you have permission to save.

## Set up once

1. Open `chrome://extensions` in regular Google Chrome. Turn on **Developer mode**.
2. Choose **Load unpacked** and select the [chrome-companion folder](../chrome-companion) containing `manifest.json`. Keep the folder in place.
3. Pin **TOC Extractor · Open Chapters** from the Extensions menu.

## Save a range

1. Open the book in regular Chrome. Open the chapter pages you want to keep and wait until you can read them. You can work in small batches.
2. From a book or chapter tab, click the extension. **Keep this chapter** reads that tab. **Collect open tabs** reads the loaded chapters of the same book in this window. Approve the site permission if prompted. Keep the popup open until it reports how many chapters were added.
3. Set **First** and **Last**. The initial range is 1 through 50. Open any missing chapters and collect again. You can close tabs after the extension has kept them. A title in the index alone is insufficient.
4. Choose **Save TXT** for a single text file. To use the desktop reader, cleanup settings or PDF writer, use **Save for desktop** to download a `.tocbook` file.
5. Quit older TOC Extractor versions. Open the local preview, choose **Import from Chrome** below Scan and select the `.tocbook`. Choose your formats and press **Save**. The app writes files under **Chrome imports** in your output folder. You can also load the [50-chapter synthetic example](../dist/Open-Chapters-example.tocbook) for a dry run.

## Limits and privacy

- The companion never navigates, reloads, opens a locked chapter, or requests cookies or history. It skips incomplete, hidden, locked or verification pages it can identify. Check the text against the displayed page if a site changes its layout.
- Chrome grants access to the current tab when you invoke the extension. Batch collection requests permission for the current FreeWebNovel host. It releases newly granted access after a completed batch. Review permissions in Chrome if the popup was closed early.
- Chapters remain in the extension's local storage on this device until you select **Clear book** and **Confirm clear**. Export first. Downloaded files remain on disk. For large books, save a range and clear it before collecting more.
- The live 50-chapter FreeWebNovel test has not passed. The companion was tested in an isolated Chromium extension profile using a simulated book with pre-granted site permission, then the resulting file was tested in the desktop app. No GitHub release was made for this preview.

[Chrome extension setup](https://developer.chrome.com/docs/extensions/get-started/tutorial/hello-world) · [Chrome site permissions](https://developer.chrome.com/docs/extensions/reference/api/permissions) · [Cloudflare supported browsers](https://developers.cloudflare.com/cloudflare-challenges/reference/supported-browsers/)
