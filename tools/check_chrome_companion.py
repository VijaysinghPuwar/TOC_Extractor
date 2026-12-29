"""Local integration test for the Chrome companion. All novel responses are fixtures."""

import json
import re
import sys
from pathlib import Path
from shutil import copytree
from tempfile import TemporaryDirectory

from playwright.sync_api import sync_playwright


def run(out: Path, site: str) -> None:
    portal = site == "fictionzone"
    manual = site == "novelping"
    with TemporaryDirectory() as tmp, sync_playwright() as pw:
        root = Path(tmp)
        addon = root / "extension"
        copytree(Path("chrome-companion"), addon)
        manifest = json.loads((addon / "manifest.json").read_text())
        # Test profile pre-grants the same site a reader would approve through the popup.
        manifest["host_permissions"] = manifest.pop("optional_host_permissions")
        (addon / "manifest.json").write_text(json.dumps(manifest))
        ctx = pw.chromium.launch_persistent_context(
            root / "test-profile",
            channel="chromium",
            headless=True,
            args=[f"--disable-extensions-except={addon}", f"--load-extension={addon}"],
        )
        worker = (
            ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event("serviceworker")
        )
        extension_id = worker.url.split("/")[2]
        book = "9007199254740993000"
        base, file_format = {
            "fictionzone": (f"https://fictionzone.net/omniportal/fq/{book}", "toc-open-fq-1"),
            "novelping": ("https://novelping.com/book/the-journey", "toc-open-ping-1"),
            "freewebnovel": ("https://freewebnovel.com/novel/the-journey", "toc-open-1"),
        }[site]
        print("Checking", base, flush=True)

        def address(n):
            if portal:
                return f"{base}/{int(book) + n}"
            if manual and n % 2 == 0:
                return f"{base}/{n}-on-the-road"
            return f"{base}/chapter-{n}"

        pages = {address(n): n for n in range(1, 55)}
        addresses = {number: url for url, number in pages.items()}
        failures = []
        loads = []

        def serve(route):
            url = route.request.url
            if url.startswith("chrome-extension://"):
                route.continue_()
                return
            loads.append(url)
            if url == base:
                html = "<h1>The Journey</h1>"
            elif url in pages:
                n = pages[url]
                body = f"Field note {n}. " + "We walked through the field at dawn. " * 12
                heading, content = "chapter", "txt"
                if manual:
                    heading, content = "chapter-title", "chapter-content"
                if portal:
                    heading, content = (
                        ("chapter-article-title", "chapter-content-refresh__body")
                        if n % 2
                        else ("hdr-chapter", "chapter-text")
                    )
                html = (
                    '<h1 class="novel-title">The Journey</h1>'
                    f'<span class="{heading}">Chapter {n}: Journey</span>'
                    f'<div class="{content}"><p>{body}</p>'
                    "<button>Share</button><p hidden>Secret</p></div>"
                )
                if n == 51:
                    html = "<title>Just a moment...</title><body>Verify you are human</body>"
                if n == 52:
                    html += "<button>Unlock this chapter</button>"
                if n == 53:
                    html = html.replace("Chapter 53", "Unnumbered" if portal else "Chapter 5")
                if n == 54:
                    html = html.replace("Chapter 54", "Chapter 5")
            elif url == unrelated:
                html = "<h1>Unrelated book</h1>"
            else:
                route.abort()
                return
            route.fulfill(content_type="text/html", body=html)

        unrelated = (
            f"https://fictionzone.net/omniportal/fq/{int(book) + 1}/1"
            if portal
            else base.replace("the-journey", "different") + "/chapter-2"
        )
        ctx.route("**/*", serve)
        browser = ctx.pages[0]
        browser.goto(base)
        popup = ctx.new_page()
        popup.set_default_timeout(15000)
        popup.on("pageerror", lambda error: failures.append(str(error)))
        popup.on("console", lambda msg: print("console", msg.text, flush=True))
        url = f"chrome-extension://{extension_id}/popup.html"
        one = ctx.new_page()
        one.goto(addresses[1])
        one.bring_to_front()
        popup.goto(url)
        popup.locator("#single").wait_for()
        assert popup.locator("#controls").is_hidden() == manual
        assert popup.locator("#txt").is_disabled()
        popup.locator("#single").click()
        popup.get_by_text("Chapter 1 ready to download.").wait_for()
        assert popup.locator("#first").input_value() == popup.locator("#last").input_value() == "1"
        popup.reload()
        popup.locator("#single").click()
        popup.get_by_text("Chapter 1 was already kept.").wait_for()
        assert popup.locator("#count").inner_text() == "1 kept on this device"
        with popup.expect_download() as single:
            popup.locator("#txt").click()
        assert single.value.suggested_filename.endswith("-1-1.txt")
        assert single.value.path().read_text().count("Field note 1.") == 1
        popup.locator("#last").fill("50")
        popup.get_by_text("Missing 2\u201350").wait_for()
        assert popup.locator("#txt").is_disabled()
        popup.locator("#last").fill("1")
        assert popup.locator("#txt").is_enabled()
        popup.locator("#last").fill("50")
        print("One chapter downloaded. Repeat, missing range and manual correction passed.")
        one.close()
        for n in [51, 52, 53, *range(49, 0, -1)]:
            ctx.new_page().goto(addresses[n])
        ctx.new_page().goto(unrelated)
        browser.bring_to_front()
        popup.reload()
        popup.get_by_text("Missing 2\u201350").wait_for()
        before = len(loads)
        popup.locator("#batch").click()
        popup.get_by_text(re.compile(r"^48 added or updated")).wait_for()
        print(
            "First batch",
            popup.locator("#status").inner_text(),
            popup.locator("#missing").inner_text(),
            flush=True,
        )
        assert popup.locator("#missing").inner_text() == "Missing 50"
        assert popup.locator("#count").inner_text() == "49 kept on this device"
        assert "3 unreadable" in popup.locator("#status").inner_text()
        assert not popup.locator("#bundle").is_enabled()
        assert len(loads) == before
        popup.locator("#auto").click()
        assert popup.locator("#last").input_value() == "49"
        assert popup.locator("#txt").is_enabled()
        final = ctx.new_page()
        final.goto(addresses[50])
        final.bring_to_front()
        popup.reload()
        popup.locator("#single").click()
        popup.get_by_text("50 chapters ready to download.").wait_for()
        print("After reopening", popup.locator("#missing").inner_text(), flush=True)
        assert popup.locator("#bundle").is_enabled()
        if portal:
            other = ctx.new_page()
            other.goto(addresses[54])
            other.bring_to_front()
            popup.reload()
            popup.locator("#single").click()
            popup.get_by_text(re.compile(r"^Conflicting chapter")).wait_for()
            assert popup.locator("#count").inner_text() == "50 kept on this device"
        out.mkdir(parents=True, exist_ok=True)
        for action in ("txt", "bundle"):
            with popup.expect_download() as saved:
                popup.locator("#" + action).click()
            download = saved.value
            download.save_as(out / download.suggested_filename)
        bundle = json.loads(next(out.glob("*.tocbook")).read_text())
        assert [r["number"] for r in bundle["chapters"]] == list(range(1, 51))
        assert bundle["format"] == file_format
        if portal:
            assert bundle["slug"] == book
            assert [r["chapterId"] for r in bundle["chapters"]] == [
                str(int(book) + n) for n in range(1, 51)
            ]
        txt = next(out.glob("*.txt")).read_text()
        assert "Secret" not in txt and "Share" not in txt
        assert all(txt.count(f"Field note {n}.") == 1 for n in range(1, 51))
        assert not failures, failures
        popup.locator("#forget").click()
        popup.locator("#forget").click()
        popup.get_by_text("0 kept on this device").wait_for()
        assert popup.locator("#txt").is_disabled()
        final.bring_to_front()
        popup.reload()
        popup.locator("#single").click()
        popup.get_by_text("Chapter 50 ready to download.").wait_for()
        assert popup.locator("#first").input_value() == popup.locator("#last").input_value() == "50"
        popup.locator("#forget").click()
        popup.locator("#forget").click()
        popup.get_by_text("0 kept on this device").wait_for()
        if manual:
            # A reader layout without a recognized story container requires
            # an explicit text selection. No tab is opened by the extension.
            final.locator(".chapter-content").evaluate("node => node.removeAttribute('class')")
            popup.locator("#single").click()
            popup.get_by_text(re.compile("Select the full chapter text")).wait_for()
            assert popup.locator("#txt").is_disabled()
            final.locator("p").first.evaluate("p => getSelection().selectAllChildren(p)")
            popup.locator("#single").click()
            popup.get_by_text("Chapter 50 ready to download.").wait_for()
            popup.locator("#forget").click()
            popup.locator("#forget").click()
            popup.get_by_text("0 kept on this device").wait_for()
        print("50 ordered chapters, TXT and bundle, no hidden or extra pages, local data cleared")
        ctx.close()


if __name__ == "__main__":
    for site in ("freewebnovel", "fictionzone", "novelping"):
        run(Path(sys.argv[1]) / site, site)
