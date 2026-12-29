"""Exercise the Chrome extension in multiple windows. All reader pages are local fixtures."""

import json
import re
from pathlib import Path
from shutil import copytree
from tempfile import TemporaryDirectory

from check_chrome_range import FREEBOOK, free_address, free_chapter
from playwright.sync_api import sync_playwright

BOOKS = 6
NOTICE = "More at Example.com [free]"
REPO = "VijaysinghPuwar/TOC_Extractor"


def check_updates(panel):
    panel.locator("#updates").click()
    # This panel can be opened while collecting. Reload must leave all jobs running.
    panel.locator("#reload").click()
    panel.get_by_text("Finish or stop all collections before reloading.").wait_for()
    panel.locator("#updates").click()


def check_txt(panel, index):
    assert panel.locator("#bundle").count() == 0
    with panel.expect_download() as saved:
        panel.locator("#txt").click()
    assert saved.value.suggested_filename == f"sample-{index}-1-50.txt"
    text = saved.value.path().read_text()
    assert re.findall(r"Window (\d+) note (\d+)\.", text) == [
        (str(index), str(n)) for n in range(1, 51)
    ]
    return text


def check_options(panel, other, original):
    panel.locator("#options").click()
    panel.locator("#storyOnly").check()
    panel.locator("#wholeLines").check()
    panel.locator("#suggestions summary").click()
    panel.locator("#lines button").filter(has_text=NOTICE).first.click()
    panel.get_by_text(re.compile("^50 matches in 50")).wait_for()
    panel.locator("#apply").click()
    other.get_by_text("Story only · Cleanup on").wait_for()
    panel.reload()
    panel.get_by_text("Story only · Cleanup on").wait_for()
    text = check_txt(panel, 0)
    assert "Chapter " not in text and "A journey" not in text and "-" * 40 not in text
    assert text.count(NOTICE) == 50  # Lines which also contain prose stay intact.
    panel.locator("#options").click()
    panel.locator("#wholeLines").uncheck()
    panel.get_by_text(re.compile("^100 matches in 50")).wait_for()
    panel.locator("#apply").click()
    panel.locator("#reader").wait_for()
    text = check_txt(panel, 0)
    assert NOTICE not in text and text.count("Still here.") == 50
    assert text.count("More at ExampleXcom [free]") == 50
    panel.locator("#options").click()
    panel.locator("#reset").click()
    panel.locator("#cancel").click()
    assert check_txt(panel, 0) == text

    # Playwright accepts the browser download instead of showing an OS dialog.
    panel.locator("#options").click()
    panel.locator("#askWhere").check()
    panel.locator("#apply").click()
    with panel.expect_download() as saved:
        panel.locator("#txt").click()
    assert saved.value.suggested_filename.endswith(".txt")
    assert saved.value.path().read_text() == text

    # Check denied permission, the exact parameters and user cancellation.
    panel.locator("#options").click()
    panel.locator("#askWhere").check()
    panel.evaluate("() => { chrome.permissions.request = async () => false }")
    panel.locator("#apply").click()
    panel.get_by_text(re.compile("^Allow Chrome downloads")).wait_for()
    panel.evaluate("""() => {
        chrome.permissions.request = async ({permissions}) => permissions.join() === 'downloads';
        chrome.downloads.download = async ({url, filename, saveAs}) => {
            window.saved = {filename, saveAs, text: await (await fetch(url)).text()};
            return 77;
        };
    }""")
    panel.locator("#apply").click()
    panel.locator("#txt").click()
    panel.get_by_text("Download started.").wait_for()
    assert panel.evaluate("window.saved") == {
        "filename": "sample-0-1-50.txt",
        "saveAs": True,
        "text": text,
    }
    panel.evaluate(
        "() => { chrome.downloads.download = async () => {throw Error('User canceled')} }"
    )
    panel.locator("#txt").click()
    panel.get_by_text(re.compile("^Save canceled")).wait_for()
    panel.locator("#options").click()
    panel.locator("#askWhere").uncheck()
    panel.locator("#storyOnly").uncheck()
    panel.locator("#reset").click()
    panel.locator("#apply").click()
    panel.locator("#reader").wait_for()
    assert check_txt(panel, 0) == original
    print("Story only, cleanup, undo, cross-window settings, Save As request and cancel passed.")


def check_cleanup(panel):
    results = panel.evaluate(r"""async () => {
        const {prepareExport} = await import('./export.js');
        const row = {number: 8, title: 'Chapter 8: Evening'};
        const run = (body, text) =>
            prepareExport([{...row, body}], {text}, true).chapters[0].body;
        const errors = [];
        for (const bodies of [['word'], ['first word', 'first'], ['word text']]) {
            try {
                const text = bodies[0] === 'word text' ? 'a'.repeat(8001) : 'word';
                prepareExport(bodies.map((body, number) => ({body, number})), {text});
            } catch (error) { errors.push(error.message) }
        }
        const body = 'Chapter 8\nEvening\nThat evening he read Chapter 8.';
        return [run(body, ''), run('Novel noVEL novelists 落novel $5', 'novel\n$5'), errors];
    }""")
    assert results[:2] == ["That evening he read Chapter 8.", "novelists 落novel"]
    errors = results[2]
    assert len(errors) == 3
    assert "Too little" in errors[0] and "repeated text" in errors[1] and "8,000" in errors[2]


def check_versions(panel):
    panel.locator("#updates").click()
    panel.evaluate("""() => {
        window.mockVersion = chrome.runtime.getManifest().version;
        window.fetch = async (url, opts) => {
            if (url !== 'https://api.github.com/repos/VijaysinghPuwar/TOC_Extractor/releases/latest'
                || opts.credentials !== 'omit' || opts.redirect !== 'error') throw Error();
            const v = window.mockVersion;
            const name = 'TOC-Extractor-' + v + '-chrome-companion.zip';
            const prefix = 'https://github.com/VijaysinghPuwar/TOC_Extractor/releases/download/v';
            return Response.json({tag_name: 'v' + v, draft: false, prerelease: false,
                assets: [{name, state: 'uploaded', size: 100,
                browser_download_url:
                    window.bad ? 'https://example.org/' : prefix + v + '/' + name}]});
        };
    }""")
    panel.locator("#check").click()
    panel.get_by_text("You have the latest version.").wait_for()
    assert panel.locator("#install").is_hidden()
    panel.evaluate("window.mockVersion = '42.0.0'")
    panel.locator("#check").click()
    link = panel.locator("#downloadUpdate")
    link.wait_for()
    panel.locator("#install").wait_for()
    assert link.get_attribute("href") == (
        f"https://github.com/{REPO}/releases/download/v42.0.0/TOC-Extractor-42.0.0-chrome-companion.zip"
    )
    panel.evaluate("window.bad = true")
    panel.locator("#check").click()
    panel.get_by_text(re.compile("^Could not verify")).wait_for()
    assert link.is_hidden()
    print("Current version, newer version, and wrong ZIP address checked.")


def run():
    with TemporaryDirectory() as tmp, sync_playwright() as pw:
        root = Path(tmp)
        addon = root / "addon"
        copytree("chrome-companion", addon)
        mf = addon / "manifest.json"
        manifest = json.loads(mf.read_text())
        manifest["host_permissions"] = manifest.pop("optional_host_permissions")
        manifest["permissions"] += manifest.pop("optional_permissions")
        mf.write_text(json.dumps(manifest))
        # Short waits in this disposable, offline copy only.
        script = addon / "range.js"
        script.write_text(
            script.read_text()
            .replace("chapterPause = 5000", "chapterPause = 55")
            .replace("sampleDelay = 1000", "sampleDelay = 35")
        )
        ctx = pw.chromium.launch_persistent_context(
            root / "profile",
            channel="chromium",
            headless=True,
            args=[f"--disable-extensions-except={addon}", f"--load-extension={addon}"],
        )
        worker = (
            ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event("serviceworker")
        )
        popup = worker.url.rsplit("/", 1)[0] + "/popup.html"
        visits = [[] for _ in range(BOOKS)]
        failures = []
        ctx.on("weberror", lambda error: failures.append(str(error.error)))

        def serve(route):
            url = route.request.url
            if url.startswith("chrome-extension://"):
                route.continue_()
                return
            match = re.fullmatch(r"https://freewebnovel\.com/novel/sample-(\d+)/chapter-(\d+)", url)
            if not match:
                failures.append(url)
                route.abort()
                return
            index, n = map(int, match.groups())
            visits[index].append(n)
            html = (
                free_chapter(n)
                .replace(FREEBOOK, f"sample-{index}")
                .replace("Field note", f"Window {index} note")
                .replace(
                    "<p hidden>",
                    f"<p>{NOTICE}</p><p>Still here. {NOTICE}</p>"
                    "<p>More at ExampleXcom [free]</p><p hidden>",
                )
            )
            route.fulfill(content_type="text/html; charset=utf-8", body=html)

        ctx.set_offline(True)
        ctx.route("**/*", serve)
        panels = []
        for index in range(BOOKS):
            address = free_address(1).replace(FREEBOOK, f"sample-{index}")
            with ctx.expect_page() as reader:
                window = worker.evaluate(
                    "() => chrome.windows.create({url:'about:blank', focused:false})"
                )
            reader.value.goto(address)
            with ctx.expect_page() as ui:
                worker.evaluate(
                    "opts => chrome.tabs.create(opts)",
                    {
                        "windowId": window["id"],
                        "url": popup,
                        "active": False,
                    },
                )
            panel = ui.value
            panel.locator("main").wait_for()
            assert panel.locator("#book").inner_text() == f"Sample {index}"
            panel.locator("#last").fill("50")
            panels.append(panel)
        for panel in panels:
            panel.locator("#run").click()
            panel.locator("#stop").wait_for()
        running = worker.evaluate(
            "async () => Object.values(await chrome.storage.session.get()).filter(x => x.running)"
        )
        assert len(running) == BOOKS and len({job["tabId"] for job in running}) == BOOKS
        job = running[0]
        reply = panels[0].evaluate(
            "job => chrome.runtime.sendMessage(job)",
            {
                **job,
                "action": "start",
                "address": free_address(1).replace(FREEBOOK, job["slug"]),
            },
        )
        assert "already collecting" in reply["error"]
        check_updates(panels[1])
        panels[0].locator("#stop").click()
        panels[0].get_by_text("Stopped.", exact=True).wait_for()
        assert panels[1].locator("#stop").is_visible()
        panels[0].locator("#run").click()
        panels[-1].reload()
        for panel in panels:
            panel.get_by_text("50 chapters ready", exact=True).wait_for(timeout=120000)
        originals = [check_txt(panel, index) for index, panel in enumerate(panels)]
        assert all(order == list(range(1, 51)) for order in visits), visits
        print(f"{BOOKS} windows x 50 chapters, no skipped, duplicate, or mixed pages.", flush=True)
        check_options(panels[0], panels[1], originals[0])
        check_cleanup(panels[0])
        check_versions(panels[0])
        assert not failures, failures
        ctx.close()


if __name__ == "__main__":
    run()
