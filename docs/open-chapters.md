# Open Chapters for Google Chrome

[Download the Chrome extension (ZIP, version 2.6.19)](https://github.com/VijaysinghPuwar/TOC_Extractor/releases/download/v2.6.19/TOC-Extractor-2.6.19-chrome-companion.zip)

Save chapters in one TXT using the Chrome tab where you already read the book. You can use the extension on its own. Only save material you have permission to keep.

## Install or update

1. Unzip the download into a folder you plan to keep.
2. Open `chrome://extensions` in Google Chrome. Turn on **Developer mode**.
3. Click **Load unpacked** and select the folder containing `manifest.json`.
4. Open Chrome's Extensions menu and pin **TOC Extractor · Open Chapters**.

**Already installed?** Leave **Developer mode** on. Finish your current range and save your files first. Copy the new files, including the `icons` folder, into the folder you originally loaded. On `chrome://extensions`, click **Reload** on the Open Chapters card. Removing the extension deletes chapters stored in Chrome.

## Check for updates

Open **Updates** in the popup, then choose **Check for updates**. You can enable daily checks when you open the extension. Each check requests the latest public GitHub release without sending book details or signing you into GitHub. A download link appears only for a newer stable release with the expected extension ZIP.

Leave **Developer mode** on and finish or stop your collections. Unzip the update into the original folder, replacing the old files. Choose **Reload extension** and verify the installed version. You can also use **Reload** on `chrome://extensions`. Chrome [distributes automatic updates through the Chrome Web Store](https://developer.chrome.com/docs/extensions/how-to/distribute). For this unpacked ZIP, the copy and reload steps are manual.

## Save chapters 1–50 as one TXT

1. Open chapter 1 in your regular Chrome tab. Make sure the chapter text is visible.
2. Click the TOC Extractor icon. Set **First** to **1** and **Last** to **50**.
3. Click **Collect range 1–50**. Leave the reading tab open. You can close the popup and reopen it on the same tab to check progress or click **Stop**.
4. When the popup says **50 chapters ready**, click **Save TXT**. Check Chrome Downloads for a file ending in `-1-50.txt`.

| Start the range | Save the finished file |
| --- | --- |
| <img src="images/collect-range.png" width="350" alt="First 1 and Last 50 with the Collect range button enabled"> | <img src="images/save-txt.png" width="350" alt="50 chapters ready with Save TXT enabled in dark mode"> |

**Keep this chapter** stores only the page in front of you. **Collect open tabs** reads already loaded chapters of the same book in this window. Approve the site permission if prompted and keep the popup open during that check. Choose **Collect range** to follow the site's visible **Next** control in one tab.

## TXT options

Select **TXT options** above **Save TXT**. Choose **Save** to remember your changes, then **Save TXT** to download one file.

| Customize the file | Check for an update |
| --- | --- |
| <img src="images/txt-options.png" width="350" alt="Story only and Save As selected with a matching line in the cleanup preview"> | <img src="images/updates.png" width="350" alt="Installed version, manual check, daily checks and reload controls"> |

- **Story text only** leaves a blank line between chapters. Turn it off to include chapter numbers, titles and dividers.
- **Ask where to save each TXT** lets you change the name and folder for each file. Allow Chrome's optional downloads permission when saving this setting. Canceling the dialog leaves your chapters intact. With this option off, Chrome follows your usual download settings.
- **Cleanup** remembers separate rules for each site. Select a line under **Review repeated lines** or type up to 100 phrases, one per line. Punctuation is literal and matching ignores case. For example, `Example.com` matches `EXAMPLE.COM` and leaves `ExampleXcom` alone.
- **Only remove matching whole lines** keeps a phrase if it occurs within a longer sentence. Repeated dialogue can be intentional, so review the example and match count before saving. No suggestion is applied automatically.
- **Clear rules** followed by **Save** restores unfiltered exports. The original chapters stay on the device. If cleanup empties a chapter or creates duplicate text, adjust the rules before downloading.

## Save 51–100 from another chapter

From chapter 21, 40, 50 or another readable chapter of the same book, set **First** to **51** and **Last** to **100**. Click **Collect range 51–100**. The extension looks for the first missing chapter in that range and skips chapters you already have. You can keep earlier chapters on the device. Only 51–100 go into this file.

On FreeWebNovel, FanMTL and GrisiaNovel the extension opens the numbered chapter address. On MTL-Novel it checks the book's links for the full chapter address. On Fictionzone it looks for a numbered link or the previous saved ID. If neither is available, it can follow the reader's visible Next or Previous controls, which takes longer. It stops if it cannot confirm the destination.

## Supported chapter pages

| Site | Open a chapter with an address like |
| --- | --- |
| FanMTL | `www.fanmtl.com/novel/book-name_1.html` |
| MTL-Novel | `mtl-novel.com/novel/book-name/chapter-1-title/` |
| FreeWebNovel | `freewebnovel.com/novel/book-name/chapter-1` |
| Fictionzone Omniportal | `fictionzone.net/omniportal/fq/book-id/chapter-id` |
| GrisiaNovel (experimental) | `grisianovel.com/novel/book-name/chapters/1` |
| NovelPing (you turn the pages) | `novelping.com/book/book-name/chapter-1-title` |

On Fictionzone, use the chapter number in the heading. The long IDs in the address identify the book and chapter. A book's index page alone cannot supply chapter text.

## Save NovelPing chapters

NovelPing's `robots.txt` excludes book pages from automated tools, so **Collect range** is unavailable there. You turn the pages and the extension keeps them.

1. Open the first chapter you want. Click the TOC Extractor icon, then **Keep chapters as I read**.
2. The icon shows **…** while it reads the page and then the chapter number, such as **1**. That chapter is kept.
3. Click **Next Chapter** on the page. Wait for the new number, usually one or two seconds, before you click again.
4. After the last chapter, open the popup and click **Save TXT**.

If you move on too quickly, the popup lists the chapter as missing. Open it again in the same tab to fill the gap. An exclamation mark means the page could not be read. Open the popup to see why.

Keeping ends when you click **Stop keeping chapters**, leave NovelPing or close the tab. Your chapters stay. **Collect open tabs** still works for chapters you already have open.

## If a chapter cannot be read

The GrisiaNovel and NovelPing readers were checked on live chapters. If the extension cannot find a text area, select the full chapter text in the tab and click **Keep this chapter**.

## If collection pauses

- **Missing 2–50** for a 1–50 range means only chapter 1 is stored. Leave **First** at 1 and **Last** at 50, then click **Collect range**.
- **Save TXT is disabled** while the range is running or incomplete. For a partial file, stop the range and set **Last** to the last consecutive chapter kept. **Use kept range** selects the lowest and highest saved numbers. Any gaps still need to be filled.
- **A site check, rate limit or locked page** pauses collection. Wait until you can read the page normally. Reopen the first missing chapter or the last saved one and click **Collect range** with the same numbers. You can also resume this way after restarting Chrome.
- **Repeated text or no usable Next button** means the extension could not confirm the next chapter. The book may end there, or the site may have skipped or misnumbered a chapter. Open the chapter named in the message, or set **Last** to the last chapter kept.
- **The site shortened this chapter** means most paragraphs were cut off with "…". Reload the page and check that you can read the full text before resuming.

## Storage and limits

- Collect up to 1,000 chapters per file. Run different books in separate tabs or windows. Each book and tab can have one collection at a time. Stopping one leaves the others running. Tabs on the same site share a delay between navigations. The collector waits for the page to settle, saves each chapter locally and waits five seconds before following **Next**. It cannot complete verification or unlock chapters.
- The companion uses the selected tab. It does not request your credentials, cookies or browsing history. **Collect open tabs** requests site access and releases newly granted access when the check finishes. Review the permission in Chrome if you close that popup early.
- Chapters stay in extension storage on this device. The extension requests `unlimitedStorage` for large books. To remove saved chapters, choose **Clear book** and **Confirm clear**. Downloaded files remain on disk.

See Google's guides to [loading an unpacked extension](https://developer.chrome.com/docs/extensions/get-started/tutorial/hello-world), [active tab access](https://developer.chrome.com/docs/extensions/develop/concepts/activeTab) and [local storage](https://developer.chrome.com/docs/extensions/reference/api/storage).
