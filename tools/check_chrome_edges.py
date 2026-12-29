"""Pages that once stopped a range or spoiled a file. All responses are local fixtures."""

import json
import re
import sys
import time
from pathlib import Path
from shutil import copytree
from tempfile import TemporaryDirectory

from playwright.sync_api import sync_playwright

BOOK = "https://freewebnovel.com/novel/the-journey/chapter-"
PORTAL = "https://fictionzone.net/omniportal/fq/777/"
PING = "https://novelping.com/book/the-journey/chapter-"
COMPLETE = "Complete."
CHECKS = []


def check(function):
    CHECKS.append(function)
    return function


def prose(n):
    return f"Field note {n}. " + "We walked through the field at dawn. " * 12


def chapter(n, title="A journey", *, story="", outside="", top="", last=False):
    link = "" if last else f'<a href="/novel/the-journey/chapter-{n + 1}">Next Chapter</a>'
    return (
        f"<title>The Journey - Chapter {n}: {title}</title>{top}<h1>The Journey</h1>"
        f"<nav>Home / The Journey / Chapter {n}: {title}</nav>"
        f'<span class="chapter">Chapter {n}: {title}</span>'
        f'<div id="article"><p>{prose(n)}</p>{story}</div>{link}{outside}'
    )


def portal_chapter(n):
    """A reader which changes its heading 300 ms before its text."""
    return f"""<h1 class="chapter-article-title">Chapter {n} A journey</h1>
        <div class="chapter-text"><p>{prose(n)}</p></div><button>Next</button><script>
        let n = {n};
        document.querySelector('button').onclick = () => {{
            n++;
            history.pushState(0, '', '/omniportal/fq/777/' + n);
            document.querySelector('h1').innerText = 'Chapter ' + n + ' A journey';
            setTimeout(() => document.querySelector('p').innerText =
                'Field note ' + n + '. ' + 'We walked through the field at dawn. '.repeat(12), 300);
        }}</script>"""


def ping_chapter(n, *, late=0, story="", outside=""):
    """NovelPing swaps the address, heading and text in place after a click.

    With late, the old text stays that long and the new text then arrives in parts.
    """
    return f"""<title>Chapter {n}</title><h1>THE JOURNEY</h1><h2>Chapter {n}: A journey</h2>
        <a class="js-chapter-nav" id="prev" href="chapter-{n - 1}-a-journey">Prev Chapter</a>
        <a class="js-chapter-nav" id="next" href="chapter-{n + 1}-a-journey">Next Chapter</a>
        <div id="chr-content" class="chr-c"><p>{prose(n)}</p><br>{story}</div>{outside}<script>
        const show = n => {{
            document.title = 'Chapter ' + n;
            document.querySelector('h2').innerText = 'Chapter ' + n + ': A journey';
            prev.href = 'chapter-' + (n - 1) + '-a-journey';
            next.href = 'chapter-' + (n + 1) + '-a-journey';
            const write = lines => {{
                document.querySelector('#chr-content').innerHTML = '<p>Field note ' + n + '. '
                    + 'We walked through the field at dawn. '.repeat(lines) + '</p><br>';
                if (lines < 12) setTimeout(write, 20, lines + 1);
            }};
            if ({late}) setTimeout(write, {late}, 4);
            else write(12);
        }};
        const number = () => Number(location.pathname.match(/chapter-(\\d+)/)[1]);
        for (const link of document.querySelectorAll('.js-chapter-nav')) link.onclick = event => {{
            event.preventDefault();
            const url = link.href;
            setTimeout(() => {{ history.pushState(0, '', url); show(number()); }}, 240);
        }};
        onpopstate = () => show(number());</script>"""


def ping(n):
    return f"{PING}{n}-a-journey"


def saved(n, text=None):
    return {"number": n, "title": f"Chapter {n}: A journey", "body": (text or prose(n)).strip()}


class Rig:
    def __init__(self, pw, root):
        extension = root / "extension"
        copytree("chrome-companion", extension)
        manifest = json.loads((extension / "manifest.json").read_text())
        manifest["host_permissions"] = manifest.pop("optional_host_permissions")
        (extension / "manifest.json").write_text(json.dumps(manifest))
        # Only shorten waits inside this disposable copy.
        worker = extension / "range.js"
        code = worker.read_text()
        for name, usual, short in (("chapterPause", 5000, 180), ("sampleDelay", 1000, 40)):
            assert f"{name} = {usual}" in code
            code = code.replace(f"{name} = {usual}", f"{name} = {short}")
        worker.write_text(code)
        self.context = pw.chromium.launch_persistent_context(
            root / "profile",
            channel="chromium",
            headless=True,
            args=[f"--disable-extensions-except={extension}", f"--load-extension={extension}"],
        )
        self.worker = (
            self.context.service_workers[0]
            if self.context.service_workers
            else self.context.wait_for_event("serviceworker")
        )
        self.url = self.worker.url.rsplit("/", 1)[0] + "/popup.html"
        self.pages = {}
        self.visited = []
        self.unfinished = []
        self.context.route("**/*", self.serve)
        self.reader = self.context.pages[0]

    def serve(self, route):
        url = route.request.url
        if url.startswith("chrome-extension://"):
            route.continue_()
        elif url.startswith("https://ads.example/"):
            self.unfinished.append(route)  # Never answered.
        elif self.pages.get(url) == "offline":
            route.abort("internetdisconnected")
        elif url in self.pages:
            self.visited += [int(n) for n in re.findall(r"\d+", url)[-1:]]
            route.fulfill(content_type="text/html; charset=utf-8", body=self.pages[url])
        else:
            route.abort()

    def open(self, url, pages, stored=()):
        self.pages = pages
        rows = {
            ("fictionzone/fq/777/" if "fq" in url else "book/the-journey/")
            + str(row["number"]): row
            for row in stored
        }
        self.worker.evaluate("rows => chrome.storage.local.set(rows)", rows)
        self.reader.goto(url, wait_until="domcontentloaded")
        self.visited.clear()
        return self.popup()

    def popup(self):
        ui = self.context.new_page()
        ui.set_default_timeout(20000)
        self.reader.bring_to_front()
        ui.goto(self.url)
        ui.locator("main").wait_for()
        return ui

    def start(self, ui, first, last):
        ui.locator("#first").fill(str(first))
        ui.locator("#last").fill(str(last))
        ui.locator("#run").click()

    def result(self, ui):
        """A finished range clears the message and marks its chapters as ready."""
        ended = ui.locator("#missing[data-ready=true]").or_(
            ui.locator("#progress").filter(has_text=re.compile("Paused|Stopped|Interrupted"))
        )
        ended.first.wait_for(timeout=45000)
        return ui.locator("#progress").inner_text() or COMPLETE

    def kill_worker(self):
        session = self.context.browser.new_browser_cdp_session()
        for target in session.send("Target.getTargets")["targetInfos"]:
            if target["type"] == "service_worker":
                session.send("Target.closeTarget", {"targetId": target["targetId"]})
        time.sleep(1)

    def collect(self, ui, first, last):
        self.start(ui, first, last)
        return self.result(ui)

    def badge(self, text, *, timeout=20):
        """Wait for the text on the extension's icon in the reading tab."""
        ask = """async () => {
            const [tab] = await chrome.tabs.query({active: true, currentWindow: true});
            return chrome.action.getBadgeText({tabId: tab.id});
        }"""
        self.reader.bring_to_front()
        end = time.monotonic() + timeout
        while (shown := self.worker.evaluate(ask)) != text:
            assert time.monotonic() < end, f"The icon shows {shown!r}, not {text!r}."
            time.sleep(0.02)

    def read_on(self, *numbers):
        for n in numbers:
            self.reader.locator("#next").click()
            self.badge(str(n))

    def rows(self):
        stored = self.worker.evaluate("() => chrome.storage.local.get(null)")
        return {row["number"]: row for row in stored.values() if "body" in row}


@check
def chapter_titles_and_story_that_sound_like_notices(rig):
    titles = ["Access Denied", "Just a Moment", "Too Many Requests", "Verify You Are Human"]
    pages = {BOOK + str(n): chapter(n, title) for n, title in enumerate(titles, 1)}
    pages[BOOK + "5"] = chapter(5, story="<p>He had to log in to access the terminal.</p>")
    comments = '<form><textarea></textarea><div class="cf-turnstile"></div></form>'
    pages[BOOK + "6"] = chapter(6, outside=comments)
    assert rig.collect(rig.open(BOOK + "1", pages), 1, 6) == COMPLETE
    assert "He had to log in to access the terminal." in rig.rows()[5]["body"]


@check
def real_notices_still_stop(rig):
    cut = "".join(f"<p>He walked over to the field and {n}…</p>" for n in range(30))
    for page, reason in (
        ("<title>Just a moment...</title><div class='cf-turnstile'></div>", "verification"),
        (chapter(2, top="<p>Verify you are human</p>"), "verification"),
        (chapter(2, top="<p>Too many requests. Slow down.</p>"), "limited access"),
        (chapter(2, outside="<p>Sign in to read Chapter 2</p>"), "locked"),
        (chapter(2, story="<p>Buy coins to unlock this chapter.</p>"), "locked"),
        (chapter(2, story="<p>You have to log in to continue reading.</p>"), "locked"),
        (chapter(2, story="<div>More <a href='/login'>Sign in to view</a></div>"), "locked"),
        (chapter(2).replace(f"<p>{prose(2)}</p>", cut), "shortened"),
    ):
        ui = rig.open(BOOK + "1", {BOOK + "1": chapter(1), BOOK + "2": page})
        result = rig.collect(ui, 1, 3)
        assert result.startswith("Paused.") and reason in result, (reason, result)
        assert list(rig.rows()) == [1] and rig.visited[-1] == 2
        ui.close()


@check
def only_missing_chapters_are_opened(rig):
    pages = {BOOK + str(n): chapter(n) for n in range(1, 31)}
    rows = [saved(n) for n in range(1, 31) if n not in (6, 20)]
    rows[2] = saved(3, prose(2))  # Saved with the previous chapter's text.
    ui = rig.open(BOOK + "5", pages, rows)
    ui.locator("#last").fill("30")
    assert rig.collect(ui, 1, 30) == COMPLETE
    assert rig.visited == [3, 6, 20], rig.visited
    assert all(row["body"].startswith(f"Field note {n}.") for n, row in rig.rows().items())
    ui.get_by_text("30 chapters ready", exact=True).wait_for()


@check
def late_text_is_never_saved_under_the_next_heading(rig):
    ui = rig.open(PORTAL + "1", {PORTAL + str(n): portal_chapter(n) for n in range(1, 9)})
    # Walking to chapter 4 leaves chapter 3's text behind for a moment.
    assert rig.collect(ui, 4, 7) == COMPLETE
    assert {n: row["body"][:13] for n, row in rig.rows().items()} == {
        n: f"Field note {n}." for n in range(4, 8)
    }


@check
def unfinished_ads_and_page_reloads(rig):
    ad = '<img src="https://ads.example/banner.png">'
    reload = """<script>if (!sessionStorage[location.pathname]) {
        sessionStorage[location.pathname] = 1;
        setTimeout(() => location.reload(), %d);
    }</script>"""
    pages = {BOOK + str(n): chapter(n, outside=ad) for n in range(1, 5)}
    pages |= {BOOK + str(n): chapter(n, outside=reload % (n * 7)) for n in range(5, 13)}
    assert rig.collect(rig.open(BOOK + "1", pages), 1, 12) == COMPLETE
    assert rig.unfinished


@check
def ad_blocks_and_split_headings(rig):
    ad = "<div id='pf-9'><p>Sponsored item</p><p>Buy it today</p></div><p>The end.</p>"
    page = chapter(1, story=ad).replace(
        '<span class="chapter">Chapter 1: A journey</span>',
        "<h2>The Journey<br>Chapter 1: A journey</h2>",
    )
    ui = rig.open(BOOK + "1", {BOOK + "1": page})
    ui.locator("#single").click()
    ui.get_by_text("Chapter 1 kept.").wait_for()
    row = rig.rows()[1]
    assert row["title"] == "Chapter 1: A journey"
    assert row["body"].split("\n") == [prose(1).strip(), "The end."], row["body"]


@check
def clear_messages(rig):
    pages = {BOOK + "1": chapter(1), BOOK + "2": chapter(2, last=True)}
    ui = rig.open(BOOK + "1", pages)
    assert "Open chapter 3 to resume, or set Last to 2." in rig.collect(ui, 1, 5)
    rig.pages = {BOOK + "1": chapter(1), BOOK + "2": chapter(2), BOOK + "3": "offline"}
    rig.reader.goto(BOOK + "2")
    assert "Check your connection, then open chapter 3" in rig.collect(ui, 1, 5)
    rig.pages = {BOOK + str(n): chapter(n) for n in range(1, 30)}
    rig.reader.goto(BOOK + "2")
    rig.start(ui, 1, 29)
    ui.locator("#progress").filter(has_text="Next: chapter").wait_for()
    rig.reader.close()
    assert "The reading tab was closed." in rig.result(ui)


@check
def double_clicks(rig):
    pages = {BOOK + str(n): chapter(n) for n in range(1, 30)}
    ui = rig.open(BOOK + "1", pages, [saved(n) for n in range(1, 11)])
    ui.locator("#forget").dblclick()
    assert ui.locator("#forget").inner_text() == "Confirm clear"
    assert len(rig.rows()) == 10 and ui.locator("#count").inner_text().startswith("10 ")
    ui.locator("#last").fill("29")
    ui.locator("#run").evaluate("button => { button.click(); button.click(); }")
    ui.locator("#stop").wait_for()
    assert ui.locator("#status").inner_text() == ""


@check
def a_stopped_worker_does_not_lock_the_popup(rig):
    ui = rig.open(BOOK + "1", {BOOK + str(n): chapter(n) for n in range(1, 60)})
    rig.start(ui, 1, 50)
    ui.locator("#progress").filter(has_text="Next: chapter").wait_for()
    ui.close()
    rig.kill_worker()
    count = len(rig.visited)
    ui = rig.popup()
    assert rig.result(ui).startswith("Interrupted.")
    assert ui.locator("#run").is_enabled() and ui.locator("#stop").is_hidden()
    assert len(rig.visited) == count
    assert rig.collect(ui, 1, 6) == COMPLETE


@check
def chapters_are_kept_as_the_reader_opens_them(rig):
    ui = rig.open(ping(1), {ping(1): ping_chapter(1)})
    assert ui.locator("#run").is_hidden() and ui.locator("#file").is_hidden()
    ui.locator("#watch").click()
    rig.badge("1")
    ui.close()  # Clicking the page closes the real popup.
    rig.read_on(*range(2, 31))
    rig.reader.go_back()
    rig.badge("29")
    # The extension reads what is open. It never loads or turns a page.
    assert rig.visited == [] and rig.reader.url == ping(29)
    rows = rig.rows()
    assert sorted(rows) == list(range(1, 31))
    assert all(row["body"] == prose(n).strip() for n, row in rows.items())
    ui = rig.popup()
    ui.get_by_text("30 chapters ready", exact=True).wait_for()
    assert ui.locator("#watch").inner_text() == "Stop keeping chapters"
    with ui.expect_download() as file:
        ui.locator("#txt").click()
    text = file.value.path().read_text()
    assert file.value.suggested_filename == "novelping-the-journey-1-30.txt"
    assert re.findall(r"Field note (\d+)\.", text) == [str(n) for n in range(1, 31)]


@check
def late_text_is_not_kept_under_the_heading_the_reader_opened(rig):
    ui = rig.open(ping(1), {ping(1): ping_chapter(1, late=600)})
    ui.locator("#watch").click()
    rig.badge("1")
    rig.read_on(*range(2, 7))
    rows = rig.rows()
    assert {n: row["body"] for n, row in rows.items()} == {n: prose(n).strip() for n in range(1, 7)}


@check
def skipped_chapters_are_reported_as_missing(rig):
    ui = rig.open(ping(1), {ping(1): ping_chapter(1)})
    ui.locator("#watch").click()
    rig.badge("1")
    # Turn two pages at once.
    rig.reader.evaluate("""() => {
        for (const n of [2, 3]) {
            history.pushState(0, '', 'chapter-' + n + '-a-journey');
            show(n);
        }
    }""")
    rig.badge("3")
    rig.read_on(4)
    ui.get_by_text("Missing 2", exact=True).wait_for()
    assert ui.locator("#txt").is_disabled() and sorted(rig.rows()) == [1, 3, 4]
    rig.reader.goto(ping(1))
    rig.badge("1")
    rig.read_on(2)
    ui.get_by_text("4 chapters ready", exact=True).wait_for()


@check
def keeping_stops_with_the_button_the_book_or_the_site(rig):
    other = ping(1).replace("the-journey", "another-book")
    pages = {ping(n): ping_chapter(n) for n in range(1, 9)}
    pages |= {other: ping_chapter(1), "https://novelping.com/book/the-journey": "<h1>Book</h1>"}
    pages[BOOK + "1"] = chapter(1)
    ui = rig.open(ping(1), pages)
    ui.locator("#watch").click()
    rig.badge("1")
    for address in (other, BOOK + "1", "https://novelping.com/book/the-journey"):
        rig.reader.goto(address)
        time.sleep(0.4)
        assert sorted(rig.rows()) == [1] and rig.badge("") is None
    rig.reader.goto(ping(2))
    rig.badge("2")
    ui.get_by_role("button", name="Stop keeping chapters").click()
    ui.get_by_role("button", name="Keep chapters as I read").wait_for()
    rig.badge("")
    rig.reader.locator("#next").click()
    rig.reader.wait_for_url(ping(3))
    time.sleep(0.4)
    assert sorted(rig.rows()) == [1, 2] and rig.badge("") is None
    stored = rig.worker.evaluate("() => chrome.storage.session.get(null)")
    assert not any(key.startswith("watch/") for key in stored), stored


@check
def notices_are_not_kept_while_reading(rig):
    ad = """<iframe srcdoc="ad"></iframe><script>
        setInterval(() => document.querySelector('iframe').srcdoc += '.', 90)</script>"""
    pages = {ping(1): ping_chapter(1, outside=ad)}
    pages[ping(2)] = "<title>Just a moment...</title><div class='cf-turnstile'></div>"
    pages[ping(3)] = ping_chapter(3, outside="<p>Sign in to read Chapter 3</p>")
    pages[ping(4)] = ping_chapter(4)
    ui = rig.open(ping(1), pages)
    ui.locator("#watch").click()
    rig.badge("1")
    for _ in range(40):  # Reloading ads do not start the chapter again.
        rig.badge("1", timeout=0)
        time.sleep(0.025)
    for n, reason in ((2, "verification"), (3, "requires sign-in")):
        rig.reader.goto(ping(n))
        rig.badge("!")
        ui.locator("#status").filter(has_text=reason).wait_for()
    rig.reader.goto(ping(4))
    rig.badge("4")
    assert sorted(rig.rows()) == [1, 4] and ui.locator("#status").inner_text() == ""
    # After the check, the same address shows the chapter.
    rig.pages[ping(2)] = ping_chapter(2)
    rig.reader.goto(ping(2))
    rig.badge("2")


@check
def reading_goes_on_after_chrome_ends_the_worker(rig):
    ui = rig.open(ping(1), {ping(1): ping_chapter(1)})
    ui.locator("#watch").click()
    rig.badge("1")
    ui.close()
    rig.kill_worker()
    for n in (2, 3):
        rig.reader.locator("#next").click()
        rig.reader.wait_for_url(ping(n))
        time.sleep(1)
    ui = rig.popup()
    ui.get_by_text("3 chapters ready", exact=True).wait_for()
    assert ui.locator("#watch").inner_text() == "Stop keeping chapters"
    # Clearing the book does not end reading. The next chapter starts it again.
    ui.locator("#forget").click()
    ui.locator("#forget").click()
    ui.get_by_text("Book cleared.").wait_for()
    rig.reader.locator("#next").click()
    ui.get_by_text("Chapter 4 ready", exact=True).wait_for()


if __name__ == "__main__":
    wanted = sys.argv[1:]
    for function in CHECKS:
        if wanted and function.__name__ not in wanted:
            continue
        with TemporaryDirectory() as tmp, sync_playwright() as pw:
            rig = Rig(pw, Path(tmp))
            function(rig)
            for route in rig.unfinished:
                route.abort()
            rig.context.close()
        print("Passed:", function.__name__.replace("_", " "), flush=True)
