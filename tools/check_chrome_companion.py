"""Local integration test for the Chrome companion. All novel responses are fixtures."""

import json
import re
import sys
from pathlib import Path
from shutil import copytree
from tempfile import TemporaryDirectory

from playwright.sync_api import sync_playwright


def run(out: Path) -> None:
    with TemporaryDirectory() as tmp, sync_playwright() as pw:
        root = Path(tmp)
        addon = root / "extension"
        copytree(Path("chrome-companion"), addon)
        manifest = json.loads((addon / "manifest.json").read_text())
        # Test profile pre-grants the same site a reader would approve through the popup.
        manifest["host_permissions"] = manifest.pop("optional_host_permissions")
        manifest["background"] = {"service_worker": "test.js"}
        (addon / "test.js").write_text("chrome.runtime.onInstalled.addListener(() => {});")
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
        base = "https://freewebnovel.com/novel/the-journey"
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
            elif url.startswith(base + "/chapter-"):
                n = int(url.split("-")[-1])
                body = f"Field note {n}. " + "We walked through the field at dawn. " * 12
                html = (
                    f'<span class="chapter">Chapter {n}: Journey</span>'
                    f'<div id="article"><p>{body}</p>'
                    "<button>Share</button><p hidden>Secret</p></div>"
                )
                if n == 51:
                    html = "<title>Just a moment...</title><body>Verify you are human</body>"
                if n == 52:
                    html += "<button>Unlock this chapter</button>"
                if n == 53:
                    html = html.replace("Chapter 53", "Chapter 5")
            elif url.endswith("/novel/different/chapter-2"):
                html = "<h1>Unrelated book</h1>"
            else:
                route.abort()
                return
            route.fulfill(content_type="text/html", body=html)

        ctx.route("**/*", serve)
        browser = ctx.pages[0]
        browser.goto(base)
        popup = ctx.new_page()
        popup.set_default_timeout(15000)
        popup.on("pageerror", lambda error: failures.append(str(error)))
        popup.on("console", lambda msg: print("console", msg.text, flush=True))
        for n in [51, 52, 53, *range(49, 0, -1)]:
            ctx.new_page().goto(f"{base}/chapter-{n}")
        ctx.new_page().goto("https://freewebnovel.com/novel/different/chapter-2")
        url = f"chrome-extension://{extension_id}/popup.html"
        browser.bring_to_front()
        popup.goto(url)
        popup.locator("#batch").wait_for()
        before = len(loads)
        popup.locator("#batch").click()
        popup.get_by_text(re.compile(r"^Added or updated")).wait_for()
        print(
            "First batch",
            popup.locator("#status").inner_text(),
            popup.locator("#missing").inner_text(),
            flush=True,
        )
        assert popup.locator("#missing").inner_text() == "Missing 50"
        assert not popup.locator("#bundle").is_enabled()
        assert len(loads) == before
        final = ctx.new_page()
        final.goto(f"{base}/chapter-50")
        final.bring_to_front()
        popup.reload()
        popup.locator("#single").click()
        popup.get_by_text(re.compile(r"^Added or updated")).wait_for()
        print("After reopening", popup.locator("#missing").inner_text(), flush=True)
        assert popup.locator("#bundle").is_enabled()
        out.mkdir(exist_ok=True)
        for action in ("txt", "bundle"):
            with popup.expect_download() as saved:
                popup.locator("#" + action).click()
            download = saved.value
            download.save_as(out / download.suggested_filename)
        bundle = json.loads(next(out.glob("*.tocbook")).read_text())
        assert [r["number"] for r in bundle["chapters"]] == list(range(1, 51))
        txt = next(out.glob("*.txt")).read_text()
        assert "Secret" not in txt and "Share" not in txt
        assert all(txt.count(f"Field note {n}.") == 1 for n in range(1, 51))
        assert not failures, failures
        popup.locator("#forget").click()
        popup.locator("#forget").click()
        popup.get_by_text("0 kept on this device").wait_for()
        print("50 ordered chapters, TXT and bundle, no hidden or extra pages, local data cleared")
        ctx.close()


if __name__ == "__main__":
    run(Path(sys.argv[1]))
