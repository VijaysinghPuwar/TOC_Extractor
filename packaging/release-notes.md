[**Download Open Chapters for Chrome (ZIP)**](https://github.com/VijaysinghPuwar/TOC_Extractor/releases/download/v2.6.19/TOC-Extractor-2.6.19-chrome-companion.zip) · [Setup guide with screenshots](https://github.com/VijaysinghPuwar/TOC_Extractor/blob/v2.6.19/docs/open-chapters.md)

## What changed in 2.6.19

- **NovelPing: Keep chapters as I read.** Click it once, then click **Next Chapter** on the page as usual. Each chapter you open is kept, and the extension's icon shows its number. You no longer need a tab for every chapter.
- NovelPing's rules do not allow automatic collection, so the extension does not turn the pages for you.

## What changed in 2.6.18

- **NovelPing chapters can be kept.** The extension called every open chapter "unreadable, locked or loading". **Keep this chapter** and **Collect open tabs** now work there.

## What changed in 2.6.17

Update if you use the Chrome extension, especially on Fictionzone or GrisiaNovel. The desktop app has no changes besides the version number.

- **Wrong text under a heading.** On Fictionzone, the first chapter of a range could be saved with the previous chapter's text. If you collected a range there with an earlier version, check its first chapter. To replace it, open that chapter and click **Keep this chapter**, then save the TXT again.
- **GrisiaNovel chapters can be read.** The site splits each chapter in two. The extension now finds and saves both halves.
- **Fewer false stops.** A chapter titled "Access Denied", a character who logs in, or an ad that never loads no longer ends a range.
- **Gaps fill quickly.** Only the missing chapters are opened.
- **Shortened chapters are refused.** If a site cuts its paragraphs short, collection pauses instead of saving them.
- **A shorter popup.** Less text, clearer messages when collection pauses, and a faster **Stop**.

**First install** — Unzip the download. Open `chrome://extensions`, turn on **Developer mode**, click **Load unpacked** and select the folder containing `manifest.json`.

**Updating** — Keep **Developer mode** on. Finish or stop all collections. Replace the files in your original folder and click **Reload** on the extension card. Removing it clears saved books. **Updates** in the popup can check GitHub for you. Installing the new files still requires a manual copy and reload.

[See the test results and limits](https://github.com/VijaysinghPuwar/TOC_Extractor/blob/v2.6.19/docs/2.6.19-tests.md)

## Download

| Your computer | File |
|---|---|
| Mac with Apple silicon (M1 or newer) | `TOC-Extractor-*-macos-arm64.dmg` |
| Mac with Intel | `TOC-Extractor-*-macos-x64.dmg` |
| Windows 10 or 11 | `TOC-Extractor-*-windows-x64-setup.exe` |
| Open Chapters for Google Chrome | [Download the extension ZIP](https://github.com/VijaysinghPuwar/TOC_Extractor/releases/download/v2.6.19/TOC-Extractor-2.6.19-chrome-companion.zip) |

On Mac, open the DMG and drag TOC Extractor to Applications. The app is not notarized. If macOS blocks the first launch, use System Settings > Privacy & Security > Open Anyway.

On Windows, run the installer. It adds TOC Extractor to the Start menu without requiring administrator access.

<details>
<summary>Earlier releases</summary>

## What changed in 2.6.16

Chrome exports a single TXT with optional titles, cleanup rules per site and a Save As option. Different books can be collected at the same time. [Read the 2.6.16 test record](https://github.com/VijaysinghPuwar/TOC_Extractor/blob/v2.6.16/docs/2.6.16-tests.md).

## What changed in 2.6.15

Open Chapters added range collection from another chapter in the same book. [Read the 2.6.15 test record](https://github.com/VijaysinghPuwar/TOC_Extractor/blob/v2.6.15/docs/2.6.15-tests.md).

## What changed in 2.6.14

- **Open Chapters for Chrome** collects readable FreeWebNovel chapters you already have open. It flags missing chapters before export. Choose **Save TXT** or **Save for desktop**, then open the `.tocbook` file with **Import from Chrome** in the desktop app. [Follow the setup guide](https://github.com/VijaysinghPuwar/TOC_Extractor/blob/v2.6.14/docs/open-chapters.md).
- The desktop app uses stable Google Chrome for scanning, sign-in, saving chapters and printing PDFs. If Chrome is missing from its standard location, the app keeps using Chromium.
- Chrome uses a separate TOC Extractor profile. Your usual Chrome windows and your previous Chromium profile are untouched. You may need to sign in to a site again.
- The app stops waiting when the same page repeatedly reloads verification. A single check can still wait for you. If the checkbox resets without a page reload, press **Stop**.

**FreeWebNovel blocked the live scan before any of the 50 requested chapters could be saved.** The companion requires you to open readable pages yourself. It does not complete a site check or fetch missing chapters.

In live tests, installed Chrome saved chapters 1 through 50 on both FanMTL and MTL-Novel. Both PDFs matched the TXT exports after removing layout differences. In a separate test with 50 simulated chapters, the companion identified a missing chapter, then exported the completed range. The desktop app imported it and produced TXT and PDF files.

## What changed in 2.6.13

- **FanMTL** now reads the chapter list already on the book page. A fix to site notice cleanup also preserves the preceding sentence. Save older affected ranges in a new folder to replace any missing text.
- **MTL-Novel** now reads the numbered rows directly, even behind a closed tab. This recovered chapters 1355 and 1716 in the 2,064-chapter book tested.
- **FreeWebNovel** now reads the chapter page picker and checks that each page belongs to the same book. Repeated pages trigger a warning.
- **Fictionzone** now reads Omniportal `fq` chapter lists without rounding long IDs and stops before the first locked chapter.
- **Browser checks** can resume on the same tab after you complete verification. The app retries a stalled browser launch once.

## Verification

The FanMTL and MTL-Novel books listed 251 and 2,064 chapters. We checked 23 chapters across six ranges, including the two missing entries. All six PDFs matched the text exports after removing layout differences.

**FreeWebNovel and Fictionzone required verification during both live runs.** Local browser and scanner tests cover their layouts and pagination. Live exports remain unverified, and the sites may still refuse access.

[Full test record](https://github.com/VijaysinghPuwar/TOC_Extractor/blob/v2.6.13/docs/2.6.13-tests.md)

## What is new in 2.6.12

From a real Windows 11 log of 2.6.11 (15,138 rows, Nov 23 to Dec 9). It covers 66 saves. 840 of the 863 retries were novelfire.net answering "HTTP 429, too many requests", often with several books saving from it at once (up to 15 on Dec 3).

- **Fixed: a busy site was asked again by every other book straight away.** When novelfire answered 429, only that chapter waited, 2 to 8 seconds, while the other books saving from the site carried on at the same pace and met the next 429. Now a busy answer pauses every book reading that site together (6, 20, 40, then 60 seconds), and the pace slows (a page every 3s, then 6s, 12s, at most 15s). Chapters that fail together slow the pace once, not once each. After 10 pages in a row come through, the pace eases back by half, until it is back to normal.
- **Fixed: a chapter lost to five 429s in a row.** SPELLCRAFT chapter 777 was given up after five tries in under a minute. A chapter the site says it is busy for is now tried six times over about three minutes, whatever the retry setting.
- **Fixed: chapters lost to pages without their story right after a busy spell.** On Dec 1, right after a burst of 429s, novelfire served pages with no story for chapters 37, 46, 88, 93, 401 and 413-414, and the single retry within a second met another one. Such a page is now tried twice more, 6 and 20 seconds later. During a busy spell it counts as one more refusal, so the whole site pauses.

Also in the log, not something the app can fix: since Dec 8, novelfire.net and freewebnovel.com put a Cloudflare check in front of every page for automated browsers. Ticking "Verify you are human" in the app's browser passes it, but the next page is checked again a second later, and after three rounds the app says the site blocks tools like this app. That is the site's choice. Checked again on Dec 9 in the app's own browser: freewebnovel.com and royalroad.com let it open one page, then put the check in front of the next (the same happens with nothing of the app's in between); novelping.com's robots.txt refuses book pages to every tool, so the app does not read it. The seven crashes on Nov 30 ("An Application Control policy has blocked this file") were Windows application control refusing one of the app's files; the app started normally from the next day.

Tested before release: all 3,130 automated tests pass (5 skipped), with 16 new ones for the busy handling. Each was checked to fail with the site-wide pause taken out. A live save was not possible: both sites in the log now check automated browsers on every page.

## New in 2.6.11

From a real Windows 11 log of 2.6.10 (36,210 rows, Nov 2 to Nov 18). It covers 124 saves and 8,524 chapters. 2,576 of the 2,581 retries were novelfire.net answering "HTTP 429, too many requests", and every one of them recovered. Three problems showed:

- **Fixed: "Missing: 283" on every Save, and a book file that stopped short.** novelfire's titles sometimes skip a number. In Bringing The Farm To Live In Another World, "chapter-283" is titled "Chapter 284 - Seeing West Wonder King" and comes straight after "Chapter 282". In AnimeMan, "chapter-364" is titled "Chapter : 365". No page is chapter 283 (or 364), but the save went looking for one. It then said "49 of 50 saved, 1 not" and wrote only "251-282.txt" (and "351-363.txt"), and pressing Save again could never fill the gap. The scan now recognises a title that skips ahead when the next address follows straight on with no page between. It notes that number as one the site does not have, and the save writes the whole range ("Done. 49 of 49 saved. The site has no chapter 283"). Chapter numbers are not changed, so ranges you already saved still join up. Folders saved with 2.6.10 are finished by pressing Save again, without fetching anything.
- **Fixed: "The novel page could not be read" when the site was only busy.** That happened four times. The novel page answered 429 three times in 26 seconds while other books were still saving from the site. The scan now tries a busy page five times over about two minutes (6, 20, 40 and 60 seconds apart). If the page is still busy after that, it says the site is busy and to scan again in a few minutes. A dropped connection is still tried three times.
- **Two extractions of one book no longer scan it twice at the same time.** 83 of the 155 scans in the log began within 90 seconds of another scan of the same book (101-150 and 151-200 opened together). Each read every list page, which doubled what the site was asked for and brought on the 429s above. The second extraction now waits for the first one's scan and uses it.

Also checked in the log, with nothing to fix: Deus Necros 695-700 "saved with the same text as another chapter" is the site's own doing ("chapter-695" and "chapter-696" are both "Chapter 695: To be King"), and the app was right to say so. The two "Not saved: 601-650" and "6-50" saves were stopped by closing the app.

Tested before release: all 3,116 automated tests pass. New tests cover each fault above, among them 16 extractions asking to scan one book at the same instant: exactly one scans and the rest wait for it. A live run with a real browser on novelfire.net saved Bringing The Farm 251-300 and AnimeMan 351-400, the two ranges that failed in the log. Both are now whole: 49 of 49 chapters, each checked against the site's pages, and the book reads "Chapter 282" then "Chapter 284". The scans also found the same skip later in both books (Farm 2274 and 2294, AnimeMan 706), so later ranges are whole too. A second live run opened two extractions of AnimeMan together (360-366 and 701-710): the book was scanned once, the other extraction waited for it, and both saves were whole ("Done. 6 of 6 saved. The site has no chapter 364"). The long stress test (40 extractions at once) was not run for this release: the test machine was out of memory.

## New in 2.6.10

From a real Windows 11 log of 2.6.9 (17,439 rows, Oct 21 to Nov 2). Every finished save was whole, and all 79 retries were novelfire.net answering "HTTP 429, too many requests" and recovered. One problem showed:

- **Fixed: a busy site stopped scans and was called "not supported".** Scanning Reborn As Noble (1,612 chapters) four times in a row, the chapter list was read to 1,601, then 1,201, 1,001 and 701 chapters, and every scan ended "Could not find the story text on chapter 801 (601, 501, 351). This site may not be supported yet". novelfire was answering 429. Saving already knew a 429 page has no story and tried again, but the scan read the busy page as a list with no chapters (so paging stopped) and as a chapter with no story. The scan now treats a busy answer as a failed load and tries again after 6, then 20 seconds. A list page that stays busy is one strike, not the end of the list. If the sample chapter stays busy, the scan says the site is busy and to wait a few minutes, not that the site may not be supported.

## New in 2.6.9

From a real run of 2.6.8 on Windows 11: three extractions of one 938-chapter novelfire.net book saved at once (chapters 196-500, 305 chapters), its log, and the saved books. Every one of the 305 chapters was compared line by line with its page on the site: nothing was missing, nothing was saved twice, and every chapter was the right one. These are the problems that comparison and the log showed:

- **Fixed: "Advertisements" left at the end of chapters.** novelfire puts the word on a line of its own at the end of some chapters, and 18 of the 305 chapters (and the 401-500 book) kept it, so a voice read it out. With Remove ad markers on (the default) a line that is only "Advertisement" or "Advertisements" is now removed. A sentence that uses the word ("the regular news, advertisements, and programs") is kept: on the 305 chapters exactly the 18 labels go and no story text.
- **Fixed: one novelfire chapter in five failed on its first try.** The site sends some chapters to readnovel.site, which sends them straight on to novelphoenix.com, the same chapter at the same address. The app took that second hop for the page changing under it, failed the attempt and tried again (63 retries in the run; one chapter needed three tries, and the next failure would have lost it). A page that moves on to the same address on another site is now waited for and read there. A page that moves anywhere else (another chapter, a home page) still fails, so a wrong chapter is never saved.
- **The log names the folder each save actually writes to.** The settings line was written only at the scan, so all three saves were logged with the previous book's folder ("E:\The Smiling Death\ch 151-200"). It is now written again when Save is pressed.

## New in 2.6.8

Tested on the book that went wrong, then under load: ten books saved at once from novelfire.net, fanmtl.com and mtl-novel.com (2,788 chapters), and ten local books of 200 to 1,000 chapters saved at once (6,000 chapters). Every saved novelfire chapter was compared word for word with its page on the site.

- **Fixed: a novelfire.net book listed only its first 195 of 938 chapters.** From chapter 196 the site's titles fall behind their addresses ("chapter-196" is titled "Chapter 195 Slug landing (Part 2)", and the last, "chapter-938", is "Chapter 934"). The scan took those links for another book's, so a list page of 100 of them counted none and the scan stopped. Such links now join the book by their address, and every chapter is numbered by its place, so chapter 938 is saved as 938.
- **A short scan no longer passes for the whole book.** The scan reads the count novelfire states ("938 Chapters"); a list that stops early is completed by address, or the scan says chapters are missing.
- **Fixed: with several books saving at once, one book's chapter could be saved into another.** fanmtl.com has no page for some chapters, and its "not found" page goes back a page after three seconds, to whatever the shared browser tab showed before. A page the site says it does not have is now reported as missing ("The site has no page for chapter(s) 206, 210"), and a page that moves on while it is read is never saved.
- **Fixed: story sentences removed as NovelFire notices.** 2.6.7's remover also took "a report given by 'One'... in the south of Amazon" and "she, who was reading a book, lifted her eyes". It is stricter now, and was checked against every paragraph of the 2,788 chapters.
- **Fixed: "who leads by example" saved as "who le".** The ad-marker rule "Ads by ..." matched inside words (there since 1.0); it now matches whole words only.
- **Cleaner text for listening:** entities and formatting tags some sites show as letters ("&nbsp;", "know&#8230;", "<em>Almost there,</em>") are cleaned, and a character such as "凸" an author puts after a sentence is no longer removed as a site tag.
- Chapters you saved with 2.6.7 keep their text. To get them again with every sentence, tick Start over and press Save.

## New in 2.6.7

From a real Windows 11 machine (16 cores, 15.8 GB): its log of 23,879 rows from 2.4.0 to 2.6.6, and the 4,229 chapters it saved.

- **Fixed: "This tale has been pilfered from NovelFire. If found on Amazon, kindly file a report."** NovelFire writes notices like this into its chapters, reworded every few chapters (stolen, purloined, unlawfully lifted, misappropriated...), and a voice reads them aloud. With Remove ad markers on (the default) they are now removed, whether a paragraph of their own or added after a story sentence, along with a bare "NovelFire" after a paragraph and "View the correct content at NovelFire". Where the site put its own name in place of the word "novel" ("who loves reading NovelFires") the word is put back. pandanovel.co serves NovelFire's chapters, so its books are cleaned the same way. On the machine's 4,229 saved chapters: 54 kinds of notice removed, not one line of story.
- **Fixed: saving more chapters of a book into the same folder.** Four ways it went wrong, all from the log and the folders on disk: a rescan that found the title in another place on the page was refused ("This folder holds another book's progress"); the same book opened from its chapter list went into a second folder; chapters whose files had been deleted stayed "not saved" however often Save was pressed; and deleting the book's folder while it saved stopped both saves with "Could not find a part of the path". Each now saves into the folder, fetches what is missing, and makes a deleted folder again.
- **Fixed: a page holding two chapters ("Chapter 31/32") cut the book short.** The book file stopped at chapter 31 and left the 18 chapters after it out. Such a page now counts for both chapters.
- **Fixed: a connection that drops now and then cost chapters and whole scans.** A page whose server never answered hung until its time limit and left "unobserved" errors in the log; it now fails at once and is tried again. Chapters are tried five times, seconds apart instead of one. The novel page and its list pages are tried three times: one dropped connection had failed a whole scan, and a 2,443-chapter book had listed only 601.
- **Fixed: a crash when the browser was replaced while a book waited on a check** ("Cannot access a disposed object").
- **Fixed: titles like "Lu Yun&#039;s crazy outburst!"**, which a voice reads as "ampersand hash"; and a title that was really a stray sentence is replaced by the chapter's own "Chapter 34: ..." line.
- **Faster on novelfire.net:** it had been read at a page every 12 seconds for weeks, 10 minutes for 50 chapters, because of two checks the old (before 2.6.3) detector imagined. Those records are forgotten; a real check teaches the careful pace again.
- **Opening the app twice** brings the open window forward, instead of starting a second copy that cannot use the browser.

Tested before release: 3,048 automated tests, with new ones for each fault above (those for the crashes and the same-folder saves were first run against 2.6.6, and failed there with the errors from the log); the stress test of 40 extractions of 50 chapters at once, then 10 more ranges, three times, all saved and checked (3 min 53 s, against 4 min 59 s for 2.6.6 on the same machine minutes apart); and live saves from pandanovel.co (68 of 68 chapters found, where 2.6.6 found 1), novelfire.net (a 2,452-chapter book listed in full) and fanmtl.com. royalroad.com and freewebnovel.com put a Cloudflare check in front of automated browsers, which you can pass in the app's browser window; wtr-lab.com does not allow tools like this app.

## New in 2.6.6

A 429-chapter book was checked word for word against its site: every chapter matched. That check found text the site itself carries that no reader wants.

- **Fixed: hidden site-name tags in the text.** Some sites tag chapters copied from another site with that site's name in look-alike letters from other alphabets, after the last sentence of a paragraph, often cut to one or two letters. 94 of the book's chapters had one, and a text-to-speech voice reads them aloud. With Remove ad markers on (the default) they are now removed. Ordinary words, accented ones included, are kept.
- **Fixed: broken characters** (a question mark in a box) that sites leave in their text are removed too.
- Chapters you saved before keep their text. To get a book without the tags, tick Start over and press Save.

## New in 2.6.5

Every part of the window was rendered at the smallest supported size (940 x 600) and at 1280 x 820 and 1920 x 1080, in light and dark, filled with the longest text a site or a failure can produce. A new test fails if any control ends outside the box it sits in.

- **Fixed: the progress bar in each extraction on the left ran past its card.** It asked for 200 pixels in a list 173 wide.
- **Fixed: a long error pushed the chapter list off the window.** Long messages now scroll inside their own box, and Open folder stays in view.
- **Fixed: a long failure reason squeezed the chapter's title to nothing.** Titles keep their room; the reason is cut short, with the whole of it on hover.
- **Fixed: long file names, site names and chapter titles** were cut off with no way to read them. Each one now ends in "..." and shows in full on hover.
- **Less repetition.** The line above the progress said "Done. 9 of 9 saved." right over "9 of 9 saved". It now says "Done.", and while saving it gives only what the progress line does not. Before a save there is no empty progress bar or "Scan a novel, choose chapters, then save." line under the steps that already say so.
- **Shorter text in Settings**, and the Save button lines up with the boxes above it when Stop is hidden.

Stress tested before release: 40 extractions of 50 chapters at once in the app, all 2,000 chapters saved in under two minutes.

## New in 2.6.4

From a real session's log on Windows 11 (16 cores, 15.8 GB) and live tests on thirteen books.

- **Fixed: novellunar.com found one chapter.** Its chapter list sits behind a "Chapters (1472)" tab that loads only when pressed. The scan now presses it, reads the site's count, and reaches the chapters past the first fifty by their address. The book is also named from its own title rather than the site's logo, so files are no longer called "Novellunar 1-50.txt".
- **Fixed: novelfire.net listed 772 of 1,472 chapters** of End of the Magic Era. Its page buttons show 1-6 and 14-15 and the rest only on later pages; a repeat of page 1 ended the reading early. Every list page is now read, lowest first.
- **Faster: extractions of the same book share their scan.** Saving 1-50, 51-100 and 101-150 in three extractions read the same list three times; the third scan took six and a half minutes and slowed the other two saves. Now the second and third start saving straight away (within 20 minutes of the first scan). Pressing Scan again still scans afresh.
- **Fixed: "Signed in." on sites where nobody signed in.** Sites built with NextAuth give every visitor cookies with "auth" in their names, which the app took for a sign-in.

Tested on this release: novellunar.com, novelfire.net, ranobes.top, fanmtl.com and mtl-novel.com scan and save; royalroad.com, freewebnovel.com and novellive.com put a Cloudflare check in front of automated browsers, which you may be able to pass in the app's browser window; wtr-lab.com does not allow tools like this app.

## New in 2.6.3

From a real session's log on Windows 11 and live tests on nine sites.

- **Fixed: the chosen chapters changed by themselves.** The From and To boxes were held to the chapters the last scan found. Scanning again, or a site that listed only its first chapters this time, quietly turned 1-50 into 1-2 (or 1-1), and Save then saved that. The boxes now keep what you typed. A range past what the scan found says so ("The scan found chapters 1 to 2 only") and Save waits, instead of saving fewer chapters. Scanning a different book still starts from its whole range.
- **Fixed: "Needs you in the browser" with nothing to do.** A short chapter whose story said "her body tensed for just a moment" was taken for the site's "Just a moment..." check page, so saving stopped at that chapter and waited. Everyday words now count only as a page's title, which is where check pages put them, and a page already showing its story is never taken for a check. novelfire.net chapter 8 of Supreme Daily Login System, which stopped every save of 1-50, now saves like any other.
- **Fixed: one false check slowed a site to a page every 12 seconds, for good.** Sites the old check saw ask only once are forgotten, so they start fast again; a real check teaches the careful pace once more.
- **Fixed: some sites' robots.txt rules were partly ignored.** A site that writes each rule under its own "User-agent: *" had only its first rule followed, and rules about the part of an address after "?" never matched. Both now follow the robots.txt standard. Sites whose robots.txt refuses chapter pages (wtr-lab.com, novelping.com) now say so plainly instead of "could not find the story text".

Tested on this release: novelfire.net, royalroad.com, ranobes.top, fanmtl.com and mtl-novel.com scan and save; freewebnovel.com and lightnovelpub.me put a security check in front of automated browsers, which you may be able to pass in the app's browser window; wtr-lab.com and novelping.com do not allow tools like this app.

## New in 2.6.2

From the load test run again on a Mac with the site made unreliable on purpose: one chapter request in ten answered "503, busy", one in five redirected, every answer 150 ms late.

- **Fixed: a site that was briefly busy cost chapters.** A busy page has no story, so it was read as a chapter whose layout did not match, which is never tried again. With one request in ten busy, 219 of 2,000 chapters were lost and only 1 of 40 extractions finished. Now a busy answer (503, 429 or any server error) is tried again after a pause, like a dropped connection: 2,000 of 2,000 with five tries, and 3 lost with the default three, which is what three tries at one in ten predicts. The same run is also more than twice as fast, because a busy page no longer waits out the whole time limit first. A site's "checking you are human" page, which can also come as a 503, is still shown to you.
- **Fixed: after a walk backward, a later walk forward could skip the chapters asked for.** Walking backward, a chapter's "next" link was recorded as the previous chapter. A later walk forward past that saved chapter then went back instead of on, and the chapters it was asked for were reported as not saved, on every try. Records written by 2.6.1 that point backward are now ignored.
- **Fixed: two extractions of one book walking in opposite directions could follow each other's links** and stop early. A page is now only shared between walks going the same way.
- **Fixed: when one of two extractions of one book ran a page or two ahead, the other opened every page again** (156 pages for 100 chapters). The last few pages opened are kept for the one behind: 104-106 for every book now.
- **Fixed (command line and Python window): an ad inside a chapter could fail that chapter.** A frame that an ad loads was treated as the chapter page itself.
- **Fixed (command line): a tab that could not be replaced was lost from the pool**, and with every tab gone the run waited forever.
- **Fixed (Python window): pictures were blocked in the window where you sign in or pass a picture check.**
- Rebuilding a release's installers by hand now builds that release's own source.

## New in 2.6.1

From a real session's log and a stress test of 40 extractions of 50 chapters each through the real window and browser.

- **Fixed: "Leave out chapter numbers and titles" now applies to the PDF too.** It used to change only the TXT book. And a site that repeats a chapter's title as the first line of its text (some sites do) no longer leaves "Chapter 151 ..." for a voice to read.
- **Fixed: saving 51-100 of a book whose site lists only chapter 1 no longer opens 1-50 again first.** A saved chapter is passed by the next link recorded when it was saved, and the walk starts from the nearest saved chapter. On a site read at a careful pace that was ten minutes with nothing to see; now it starts at once.
- **Fixed: two extractions of the same book started together no longer open every page twice.** One opens the page and the other uses it, so both go at the site's full pace.
- **Fixed: with memory short, every book shared a single browser tab.** A 16 GB machine with a browser and a few apps open is already below the 20% free line, and 40 books crawled on one tab. Up to 4 tabs now keep working while memory is short; only below 8% free does everything share one.
- The window shows progress while it follows links to reach a range, and says when a finished book is waiting its turn for its PDF.

## New in 2.6.0

Load tested with 40 extractions running at once, 50 chapters each - 2,000 chapters - against a local stand-in for the reading sites, on Windows 11 with 15.2 GB and 16 logical cores. Not against the real sites: two thousand requests aimed at someone else's server is an attack, not a test, and it would measure their rate limiter rather than this app. Every chapter was re-read from disk afterwards and checked for gaps, empty files, filenames Windows cannot store, and a matching checkpoint.

Two bugs it found. Each has a regression test that was checked against the unfixed code first, so it is known to catch the bug and not merely to pass.

- **Fixed: a chapter could be lost to a refused connection.** A refused or reset connection was being reported as a *blocked address*. Blocked addresses are deliberately never retried, on the reasoning that a disallowed one stays disallowed, so the chapter was abandoned on its first attempt with its retries unspent. A refused connection does not stay refused, and under load it is the ordinary failure rather than a rare one. This is the one most likely to have been noticed on a slower or busier machine.

- **Fixed: a chapter that ran past its time limit could break the next one.** When the limit fired, the browser tab went back into the pool while Chromium was still loading the abandoned page. The next chapter to use that tab collided with it and failed for a reason that had nothing to do with it. The tab is now replaced before it is handed on.

Also:

- **Fixed on Windows: robots.txt was quietly being skipped for some sites.** Windows ships a list of certificate authorities that still contains long-expired ones, and Python does not ask Windows to check certificates: it copies that list and decides for itself, which could make it reject a site every browser on the same machine opens without complaint. Because a robots.txt that cannot be read is treated as permitting everything, those sites silently lost their robots.txt rules. The check is now handed back to Windows.

- **The command line will not accept more at once than the computer can hold.** It lowers the number to what the machine's memory and cores allow, says that it did, and lowers it further when memory is already short.

- **Pictures, video and web fonts are no longer loaded** while the tool reads on its own, since none of them can affect the text it saves. That is bandwidth the site no longer has to serve. It is not a memory saving: measured, the memory is the same, because what a browser costs is its processes, not the images they decode. `--with-images` puts them back.

- Every browser routing step now copes with a request that has already gone away. A live site produced an error from inside the handler, where it reached no caller and left the page waiting for its own timeout instead of failing cleanly.

- **Developer:** `make` works on Windows now, where it had been looking for a folder layout that only exists on macOS and Linux. `make stress` runs the load test above.

## A note on running many at once

Forty at a time is a stress test, not a recommendation. On a 16 GB machine it finishes and every chapter is correct, but memory runs out and the work ends up waiting on the disk. Around eight at a time is what that machine sustains comfortably.

</details>
