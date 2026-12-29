"""The extension as shipped, with only the access a click on its icon gives.

The other checks grant site access in advance. All pages are local fixtures.
"""

import json
import time
from pathlib import Path
from tempfile import TemporaryDirectory

from check_chrome_edges import BOOK, chapter, ping, ping_chapter, prose
from playwright.sync_api import sync_playwright


class Icon:
    """Click the extension's icon and use the popup Chrome opens."""

    def __init__(self, context, worker):
        self.extension = worker.url.split("/")[2]
        self.worker = worker
        self.cdp = context.browser.new_browser_cdp_session()
        self.wait = context.pages[0].wait_for_timeout  # Also receives replies.
        self.replies = []
        self.cdp.on("Target.receivedMessageFromTarget", lambda e: self.replies.append(e["message"]))

    def until(self, ready):
        end = time.monotonic() + 20
        while not (value := ready()):
            assert time.monotonic() < end, "Timed out."
            self.wait(50)
        return value

    def targets(self, kind):
        found = self.cdp.send("Target.getTargets", {"filter": [{"type": kind}]})
        return found["targetInfos"]

    def click(self, page):
        page.bring_to_front()
        tab = next(t for t in self.targets("tab") if t["url"] == page.url)
        action = {"id": self.extension, "targetId": tab["targetId"]}
        self.cdp.send("Extensions.triggerAction", action)
        popup = self.until(lambda: [t for t in self.targets("page") if "popup.html" in t["url"]])[0]
        self.popup = popup["targetId"]
        attached = self.cdp.send("Target.attachToTarget", {"targetId": self.popup})
        self.session = attached["sessionId"]
        self.until(lambda: self.run("!document.querySelector('main').hidden"))

    def run(self, expression):
        self.replies.clear()
        call = {"id": 1, "method": "Runtime.evaluate", "params": {"expression": expression}}
        message = {"sessionId": self.session, "message": json.dumps(call)}
        self.cdp.send("Target.sendMessageToTarget", message)
        self.until(lambda: self.replies)
        return json.loads(self.replies[0])["result"]["result"].get("value")

    def close(self):
        self.cdp.send("Target.closeTarget", {"targetId": self.popup})

    def badge(self, text):
        ask = """async () => {
            const [tab] = await chrome.tabs.query({active: true, currentWindow: true});
            return chrome.action.getBadgeText({tabId: tab.id});
        }"""
        self.until(lambda: self.worker.evaluate(ask) == text)

    def stored(self, area):
        return self.worker.evaluate(f"() => chrome.storage.{area}.get(null)")


def main():
    extension = Path("chrome-companion").resolve()
    pages = {ping(n): ping_chapter(n) for n in (1, 5, 6)} | {BOOK + "1": chapter(1)}
    label = "document.querySelector('#watch').innerText"
    with TemporaryDirectory() as tmp, sync_playwright() as pw:
        context = pw.chromium.launch_persistent_context(
            tmp,
            channel="chromium",
            headless=True,
            args=[
                f"--disable-extensions-except={extension}",
                f"--load-extension={extension}",
                "--enable-unsafe-extension-debugging",
            ],
        )
        workers = context.service_workers
        worker = workers[0] if workers else context.wait_for_event("serviceworker")
        context.route(
            "https://**/*", lambda r: r.fulfill(content_type="text/html", body=pages[r.request.url])
        )
        page = context.pages[0]
        page.goto(ping(1))
        icon = Icon(context, worker)
        access = "async () => (await chrome.permissions.getAll()).origins"
        assert worker.evaluate(access) == []

        icon.click(page)
        icon.run("document.querySelector('#watch').click()")
        icon.badge("1")
        assert icon.run(label) == "Stop keeping chapters"
        icon.close()
        for n in (2, 3, 4):
            page.locator("#next").click()
            icon.badge(str(n))
        page.goto(ping(5))  # Loads the page in full.
        icon.badge("5")
        rows = icon.stored("local")
        assert {row["number"]: row["body"] for row in rows.values()} == {
            n: prose(n).strip() for n in range(1, 6)
        }
        print("Five chapters kept in one tab with no site access.")

        # Access ends with the site, and so does reading.
        page.goto(BOOK + "1")
        icon.until(lambda: not icon.stored("session"))
        page.goto(ping(6))
        time.sleep(3)
        assert len(icon.stored("local")) == 5
        icon.click(page)
        assert icon.run(label) == "Keep chapters as I read"
        icon.run("document.querySelector('#watch').click()")
        icon.badge("6")
        assert worker.evaluate(access) == []
        print("Leaving the site ended it. One click started it again.")
        context.close()


if __name__ == "__main__":
    main()
