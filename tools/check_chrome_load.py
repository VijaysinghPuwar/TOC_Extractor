"""Collect many books at once while pages fail and the worker is killed. Local fixtures only.

Each fault happens once per chapter. A simulated reader follows the popup's message and
resumes. Every chapter in every TXT must then match its page exactly.
"""

import argparse
import json
import time
from collections import Counter
from pathlib import Path
from random import Random
from shutil import copytree
from tempfile import TemporaryDirectory

from playwright.sync_api import sync_playwright

PAUSE = 60
SITES = ("fanmtl", "mtl-novel", "freewebnovel", "grisianovel", "fictionzone")
FAULTS = {
    "offline": "did not load",
    "limited": "limited access",
    "challenge": "verification",
    # The shortened wait can run out while this script serves many books.
    "slow": "Could not confirm",
    "reload": None,
    "late": None,
}
WORDS = ("river", "lord", "walked", "over", "mountain", "gate", "seven", "quiet", "disciples")


class Book:
    def __init__(self, index, site, chapters, words, faults, seed):
        self.index, self.site, self.chapters = index, site, chapters
        self.words, self.rate, self.seed = words, faults, seed
        self.slug = str(9007199254740993000 + index) if site == "fictionzone" else f"book-{index}"
        self.seen = set()

    def address(self, n):
        return {
            "fanmtl": f"https://www.fanmtl.com/novel/{self.slug}_{n}.html",
            "mtl-novel": f"https://mtl-novel.com/novel/{self.slug}/chapter-{n}-part-{n}/",
            "freewebnovel": f"https://freewebnovel.com/novel/{self.slug}/chapter-{n}",
            "grisianovel": f"https://grisianovel.com/novel/{self.slug}/chapters/{n}",
            "fictionzone": f"https://fictionzone.net/omniportal/fq/{self.slug}/{7000 + n}",
        }[self.site]

    def lines(self, n):
        random = Random(f"{self.seed}-{self.index}-{n}-text")
        text = [f"Book {self.index} note {n}."]
        text += [" ".join(random.choices(WORDS, k=40)) + "." for _ in range(self.words // 40)]
        return [*text, f"End of book {self.index} note {n}."]

    def fault(self, n):
        """Chosen by the seed. Later visits to the same chapter load normally."""
        random = Random(f"{self.seed}-{self.index}-{n}-fault")
        if n in self.seen or random.random() >= self.rate:
            return None
        self.seen.add(n)
        return random.choice(list(FAULTS))

    def page(self, n, fault):
        if fault == "limited":
            return "<title>429 Too Many Requests</title><h1>Too many requests</h1>"
        if fault == "challenge":
            return "<title>Just a moment...</title><p>Verify you are human</p>"
        text = "".join(f"<p>{line}</p>" for line in self.lines(n))
        link = f'<a href="{self.address(n + 1)}">Next</a>' if n < self.chapters else ""
        html = {
            "fanmtl": f'<article id="chapter-article"><h2>Chapter {n}: Part {n}</h2>'
            f'<div class="chapter-content">{text}</div>{link}</article>',
            "mtl-novel": f'<div id="chapter-reader"><h1 class="main-title">Chapter {n}: Part {n}'
            f'</h1><div id="chapter-par">{text}</div>{link}</div>',
            "freewebnovel": f'<span class="chapter">Chapter {n}: Part {n}</span>'
            f'<div id="article">{text}</div>{link}',
            "grisianovel": f'<div class="reader-doc"><h1>Book · Chapter {n}<br>Part {n}</h1>'
            f'<div class="override-author-css">{text}</div>{link}</div>',
            "fictionzone": f'<h1 class="chapter-article-title">Chapter {n}: Part {n}</h1>'
            f'<div class="chapter-text">{text}</div>{link}',
        }[self.site]
        if fault == "late":
            show = "setTimeout(() => late.hidden = false, 200)"
            html = f"<div hidden id=late>{html}</div><script>{show}</script>"
        if fault == "reload":
            html += "<script>setTimeout(() => location.reload(), 15)</script>"
        return html

    def text(self):
        parts = [f"Chapter {n}: Part {n}\n\n" + "\n".join(self.lines(n)) for n in self.numbers()]
        return ("\n\n" + "-" * 40 + "\n\n").join(parts) + "\n"

    def numbers(self):
        return range(1, self.chapters + 1)


def run(books, kills, timeout):
    with TemporaryDirectory(ignore_cleanup_errors=True) as tmp, sync_playwright() as pw:
        root = Path(tmp)
        extension = root / "extension"
        copytree("chrome-companion", extension)
        manifest = json.loads((extension / "manifest.json").read_text())
        manifest["host_permissions"] = manifest.pop("optional_host_permissions")
        (extension / "manifest.json").write_text(json.dumps(manifest))
        # Only shorten waits inside this disposable copy.
        script = extension / "range.js"
        code = script.read_text()
        for usual, short in (("chapterPause = 5000", PAUSE), ("sampleDelay = 1000", 60)):
            assert usual in code
            code = code.replace(usual, usual.split("=")[0] + f"= {short}")
        script.write_text(code)
        ctx = pw.chromium.launch_persistent_context(
            root / "profile",
            channel="chromium",
            headless=True,
            args=[f"--disable-extensions-except={extension}", f"--load-extension={extension}"],
        )
        worker = (
            ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event("serviceworker")
        )
        popup = worker.url.rsplit("/", 1)[0] + "/popup.html"
        pages = {book.address(n): (book, n) for book in books for n in book.numbers()}
        later, unexpected, met = [], [], Counter()
        loads = {site: [] for site in SITES}

        def serve(route):
            url = route.request.url
            if url.startswith("chrome-extension://"):
                route.continue_()
                return
            if url not in pages:
                unexpected.append(url)
                route.abort()
                return
            book, n = pages[url]
            loads[book.site].append(time.monotonic())
            fault = book.fault(n)
            met[fault] += 1
            if fault == "offline":
                route.abort("internetdisconnected")
                return
            reply = {"content_type": "text/html; charset=utf-8", "body": book.page(n, fault)}
            if fault == "slow":
                later.append((time.monotonic() + 0.7, route, reply))
            else:
                route.fulfill(**reply)

        ctx.route("**/*", serve)
        ctx.on("weberror", lambda error: unexpected.append(str(error.error)))
        monitor = ctx.new_page()
        monitor.goto(popup)

        def settle(seconds):
            """Keep serving pages, including the slow ones, for a while."""
            until = time.monotonic() + seconds
            while time.monotonic() < until:
                for item in [item for item in later if item[0] <= time.monotonic()]:
                    later.remove(item)
                    item[1].fulfill(**item[2])
                monitor.wait_for_timeout(20)

        readers, panels = [], []
        for book in books:
            book.seen.add(1)  # Every book starts on a readable page.
            with ctx.expect_page() as reader:
                window = monitor.evaluate(
                    "() => chrome.windows.create({url: 'about:blank', focused: false})"
                )
            reader.value.goto(book.address(1))
            options = {"windowId": window["id"], "url": popup, "active": False}
            with ctx.expect_page() as ui:
                monitor.evaluate("options => chrome.tabs.create(options)", options)
            ui.value.locator("main").wait_for()
            ui.value.locator("#last").fill(str(book.chapters))
            readers.append(reader.value)
            panels.append(ui.value)
        started = time.monotonic()
        for panel in panels:
            panel.locator("#run").click()
        print(f"{len(books)} books started", flush=True)

        progress = "async () => Object.values(await chrome.storage.session.get())"
        total = sum(book.chapters for book in books)
        done, reasons, visits = set(), Counter(), Counter()
        next_kill = 1
        while len(done) < len(books):
            assert time.monotonic() - started < timeout, f"{len(done)} of {len(books)} finished"
            settle(0.15)
            states = {state["slug"]: state for state in monitor.evaluate(progress)}
            kept = sum(max(0, state["through"]) for state in states.values())
            if next_kill <= kills and kept > total * next_kill / (kills + 1):
                next_kill += 1
                session = ctx.browser.new_browser_cdp_session()
                for target in session.send("Target.getTargets")["targetInfos"]:
                    if target["type"] == "service_worker":
                        session.send("Target.closeTarget", {"targetId": target["targetId"]})
                session.detach()
                settle(0.3)
                for index, panel in enumerate(panels):
                    if index not in done:
                        panel.reload()
                        panel.locator("main").wait_for()
                print(f"Worker killed with {kept} of {total} chapters kept", flush=True)
                settle(0.5)
                continue
            for index, book in enumerate(books):
                state = states.get(book.slug)
                if index in done or not state or state["running"]:
                    continue
                message = state["message"]
                if message == "Complete.":
                    done.add(index)
                    continue
                known = [reason for reason in FAULTS.values() if reason and reason in message]
                interrupted = message.startswith("Interrupted.")
                assert known or interrupted, f"{book.address(1)}: {message}"
                reasons["interrupted" if interrupted else known[0]] += 1
                # Open the first missing chapter, as the message asks, and resume.
                target = state["through"] + 1
                book.seen.add(target)  # Readers resume once the page is readable.
                visits[book.site] += 1
                readers[index].goto(book.address(target))
                panels[index].locator("#run:enabled").click()
        elapsed = time.monotonic() - started

        for index, book in enumerate(books):
            panels[index].locator("#missing[data-ready=true]").wait_for()
            with panels[index].expect_download() as saved:
                panels[index].locator("#txt").click()
            text = saved.value.path().read_text()
            assert text == book.text(), f"{book.site} {book.slug} differs from its pages"
        for site, times in loads.items():
            # Reloads by a page and visits by the reader are not the extension's.
            own = len(times) - visits[site] - met["reload"] - sum(b.site == site for b in books)
            if own > 1:
                assert times[-1] - times[0] >= own * PAUSE / 1000 * 0.9, f"{site} was hurried"
        assert not unexpected, unexpected[:3]
        faults = {name: count for name, count in met.items() if name}
        print(f"{total} chapters in {elapsed:.0f} s. Pages with faults: {faults}")
        print(f"Resumed after: {dict(reasons)}. Every TXT matches its pages exactly.")
        ctx.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--books", type=int, default=10)
    parser.add_argument("--chapters", type=int, default=40)
    parser.add_argument("--words", type=int, default=400, help="words in each chapter")
    parser.add_argument("--faults", type=float, default=0.12, help="share of faulty chapters")
    parser.add_argument("--kills", type=int, default=2, help="times to kill the worker")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--timeout", type=int, default=600)
    args = parser.parse_args()
    run(
        [
            Book(i, SITES[i % len(SITES)], args.chapters, args.words, args.faults, args.seed)
            for i in range(args.books)
        ],
        args.kills,
        args.timeout,
    )
