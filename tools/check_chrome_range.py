"""Local range tests. All navigation is intercepted and reader pages are synthetic."""

import argparse
import json
import re
from pathlib import Path
from shutil import copytree
from tempfile import TemporaryDirectory

from playwright.sync_api import sync_playwright

PORTAL = "9007199254740993000"
FREEBOOK = "the-journey"


def portal_address(n: int) -> str:
    return f"https://fictionzone.net/omniportal/fq/{PORTAL}/{9007199254740993100 + n}"


def free_address(n: int) -> str:
    return f"https://freewebnovel.com/novel/{FREEBOOK}/chapter-{n}"


def free_chapter(n: int, *, obstacle: str = "") -> str:
    heading = f"Chapter {n}: A journey"
    text = f"Field note {n}. " + "We walked through the field at dawn. " * 12
    link = free_address(n + 1)
    # Include unrelated, out-of-order and disabled links ahead of the valid one.
    controls = (
        '<a href="/novel/another-book/chapter-2">Next Chapter</a>'
        f'<a href="{free_address(n + 2)}">Next Chapter</a>'
        f'<a aria-disabled="true" href="{link}">Next Chapter</a>'
        f'<a href="https://example.org/novel/{FREEBOOK}/chapter-{n + 1}">Next Chapter</a>'
    )
    if not obstacle:
        controls += f'<a href="/novel/{FREEBOOK}/chapter-{n + 1}">Next Chapter</a>'
    return (
        f'<h1 class="tit">Book</h1><span class="chapter">{heading}</span>'
        f'<nav>{controls}</nav><div class="txt">Outer layout'
        f'<div id="article"><p>{heading}</p><p>{text}</p>'
        '<div id="pf-123">Sponsored item</div><p hidden>Invisible</p>'
        f"</div></div><nav>{controls}</nav>"
    )


def portal_chapter(n: int, *, obstacle: str = "") -> str:
    heading = f"Chapter {n} A journey"
    text = f"Field note {n}. " + "We walked through the field at dawn. " * 12
    control = f'<a href="{portal_address(n + 1)}">Next &rsaquo;</a>'
    if n % 2 == 0:
        control = f"""<button onclick="location.href='{portal_address(n + 1)}'">Next</button>"""
    if obstacle == "wrong":
        control = '<a href="https://fictionzone.net/omniportal/fq/85/9">Next</a>'
    return (
        f'<h1 class="chapter-article-title">{heading}</h1>'
        f'<div class="chapter-content-refresh__body"><div>ad</div><p>{text}</p></div>'
        f'<a href="{portal_address(n - 1)}">Previous</a>'
        f"<button hidden>Next</button>{control}"
    )


def fan_address(n: int) -> str:
    return f"https://www.fanmtl.com/novel/the-journey_{n}.html"


def fan_chapter(n: int, *, obstacle: str = "") -> str:
    link = (
        fan_address(n + 1).replace("the-journey", "another-book")
        if obstacle
        else fan_address(n + 1)
    )
    return (
        '<article id="chapter-article"><div class="titles"><h1>Outer layout</h1>'
        f'<h2>Chapter {n}: A journey</h2></div><div class="chapter-content">'
        f"<p>Field note {n}. {'A reminder of the summer. ' * 12}</p>"
        "<p>“Keep the last line.” Visit NovelPing for the full chapter.</p>"
        "<p>[Final score] Enjoying the story? Read on at novelping dot com.</p>"
        "<p>“Visit NovelPing for the full chapter.”</p></div>"
        f'<a class="chnav next" href="{link}"><span>Next</span><i>chevron_right</i></a></article>'
    )


def mtl_address(n: int) -> str:
    return f"https://mtl-novel.com/novel/the-journey/chapter-{n}-the-beginning/"


def mtl_chapter(n: int, *, obstacle: str = "") -> str:
    link = mtl_address(n + 2 if obstacle else n + 1)
    return (
        f'<article id="chapter-reader"><h1 class="main-title">Chapter {n}: A journey</h1>'
        f'<div id="chapter-par"><p>Field note {n}. {"A reminder of the summer. " * 12}</p>'
        '<div class="chapter-ad">Sponsored item</div></div>'
        f'<a class="next" href="{link}">Next &raquo;</a></article>'
    )


def grisia_address(n: int) -> str:
    return f"https://grisianovel.com/novel/the-journey/chapters/{n}"


def grisia_chapter(n: int, *, obstacle: str = "") -> str:
    link = grisia_address(n + 2 if obstacle else n + 1)
    # The site's own layout: the number above the name, and the text in two
    # halves with an ad between them.
    return (
        f'<div class="reader-doc"><main><header><h1><span>The Journey · Chapter {n}</span>'
        "<br>A journey</h1></header>"
        f'<div class="override-author-css"><p>Field note {n}. {"A reminder of the summer. " * 12}'
        '</p></div><div class="my-6">Sponsored item</div>'
        '<div class="override-author-css override-author-css--segunda-metade">'
        f"<p>Second half of {n}.</p></div></main>"
        f'<a href="{link}" aria-label="Next chapter">→</a></div>'
    )


SITES = {
    "fanmtl": (fan_address, fan_chapter),
    "mtl-novel": (mtl_address, mtl_chapter),
    "freewebnovel": (free_address, free_chapter),
    "fictionzone": (portal_address, portal_chapter),
    "grisianovel": (grisia_address, grisia_chapter),
}


def run(out: Path, site: str, *, full_delay: bool = False) -> None:
    address, chapter = SITES[site]
    portal = site == "fictionzone"
    print("Testing", address(1), flush=True)
    out.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory() as tmp, sync_playwright() as pw:
        root = Path(tmp)
        extension = root / "addon"
        copytree("chrome-companion", extension)
        mf = extension / "manifest.json"
        manifest = json.loads(mf.read_text())
        for icons in (manifest["icons"], manifest["action"]["default_icon"]):
            for size, file in icons.items():
                png = (extension / file).read_bytes()
                assert png[:8] == b"\x89PNG\r\n\x1a\n"
                assert png[16:24] == int(size).to_bytes(4, "big") * 2
        manifest["host_permissions"] = manifest.pop("optional_host_permissions")
        mf.write_text(json.dumps(manifest))
        if not full_delay:
            # Only shorten waits inside this disposable copy against intercepted requests.
            worker = extension / "range.js"
            worker.write_text(
                worker.read_text()
                .replace("chapterPause = 5000", "chapterPause = 180")
                .replace("sampleDelay = 1000", "sampleDelay = 40")
            )
        ctx = pw.chromium.launch_persistent_context(
            root / "profile",
            channel="chromium",
            headless=True,
            color_scheme="dark" if portal else "light",
            device_scale_factor=2 if portal else 1,
            args=[f"--disable-extensions-except={extension}", f"--load-extension={extension}"],
        )
        background = (
            ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event("serviceworker")
        )
        popup_url = background.url.rsplit("/", 1)[0] + "/popup.html"
        visited = []
        unexpected = []
        obstacles = {4: "<h1>Verify you are human</h1>"}
        numbers = {address(n): n for n in range(1, 111)}

        def serve(route):
            url = route.request.url
            if url.startswith("chrome-extension://"):
                route.continue_()
                return
            if site == "mtl-novel" and url == "https://mtl-novel.com/novel/the-journey/":
                visited.append("index")
                route.fulfill(
                    content_type="text/html",
                    body=f'<a href="{mtl_address(51)}">The next part</a>'
                    f'<a href="{mtl_address(103)}">Another part</a>',
                )
                return
            if url not in numbers:
                unexpected.append(url)
                route.abort()
                return
            n = numbers[url]
            visited.append(n)
            route.fulfill(
                content_type="text/html; charset=utf-8", body=obstacles.get(n, chapter(n))
            )

        ctx.route("**/*", serve)
        reader = ctx.pages[0]
        reader.goto(address(1))

        def panel():
            ui = ctx.new_page()
            reader.bring_to_front()
            ui.goto(popup_url)
            ui.locator("#run").wait_for(state="attached")
            ui.locator("main").wait_for()
            assert ui.locator("header img").evaluate("(img) => img.naturalWidth > 0")
            assert ui.locator("body").bounding_box()["height"] <= 600
            return ui

        popup = panel()
        if portal:
            popup.locator("#single").click()
            popup.get_by_text("Chapter 1 ready", exact=True).wait_for()
        assert popup.locator("#first").input_value() == "1"
        popup.locator("#last").fill("50")
        popup.locator("#run").click()
        popup.locator("#stop").wait_for()
        popup.close()
        reader.wait_for_url(address(4), timeout=40000)
        popup = panel()
        popup.get_by_text(re.compile("Paused.*verification")).wait_for(timeout=8000)
        assert visited == [1, 2, 3, 4]
        assert popup.locator("#txt").is_disabled()
        assert popup.locator("#count").inner_text() == "3 kept"
        print("Popup closed, stopped at verification, 3 kept, no retries.", flush=True)
        obstacles.clear()
        reader.reload()
        # A Playwright polling round trip can take longer than the compressed
        # test pause. Click Stop in the popup as soon as it renders chapter 4.
        popup.locator("#progress").evaluate(
            """progress => {
                const observer = new MutationObserver(() => {
                    if (!progress.textContent.startsWith("Next: chapter 5")) return;
                    observer.disconnect();
                    document.getElementById("stop").click();
                });
                observer.observe(progress, {childList: true});
            }"""
        )
        popup.locator("#run").click()
        popup.get_by_text("Stopped.", exact=True).wait_for()
        assert visited[-1] == 4
        popup.locator("#run").click()
        popup.locator("#missing[data-ready=true]").wait_for(timeout=450000 if full_delay else 60000)
        assert visited == [1, 2, 3, 4, *range(4, 51)], visited
        assert popup.locator("#count").inner_text() == "50 kept"
        assert popup.locator("body").bounding_box()["height"] <= 600
        assert len(ctx.pages) == 2
        if not portal:
            assert popup.locator("#source").inner_text() == "On chapter 50"
        assert popup.locator("#bundle").count() == 0
        with popup.expect_download() as saved:
            popup.locator("#txt").click()
        download = saved.value
        assert download.suggested_filename.endswith("-1-50.txt")
        path = out / download.suggested_filename
        download.save_as(path)
        txt = path.read_text()
        assert re.findall(r"Field note (\d+)\.", txt) == [str(n) for n in range(1, 51)]
        assert "ad" not in txt.splitlines()
        stored = background.evaluate("() => chrome.storage.local.get(null)")
        rows = sorted(
            (row for row in stored.values() if "body" in row), key=lambda row: row["number"]
        )
        assert [r["number"] for r in rows] == list(range(1, 51))
        if portal:
            assert [r["chapterId"] for r in rows] == [
                address(n).split("/")[-1] for n in range(1, 51)
            ]
        else:
            for unwanted in ("Outer layout", "Invisible", "Sponsored item", "Next Chapter"):
                assert unwanted not in txt
            assert txt.count("A journey") == 50
            if site == "fanmtl":
                expected = (
                    "“Keep the last line.”\n[Final score]\n“Visit NovelPing for the full chapter.”"
                )
                assert txt.count(expected) == 50
            if site == "grisianovel":
                assert [f"Second half of {n}." in txt for n in range(1, 51)] == [True] * 50
                assert re.findall(r"^Chapter (\d+): A journey$", txt, re.M) == [
                    str(n) for n in range(1, 51)
                ]
        print("Manual stop, resume, 50 in one TXT, no ad labels.", flush=True)
        # Request a second range from inside, before or after the saved book.
        start = {
            "fanmtl": 50,
            "mtl-novel": 21,
            "fictionzone": 40,
            "freewebnovel": 107,
            "grisianovel": 21,
        }[site]
        reader.goto(address(start))
        popup.close()
        popup = panel()
        popup.locator("#first").fill("51")
        popup.locator("#last").fill("100")
        before = len(visited)
        popup.locator("#run").click()
        popup.locator("#missing[data-ready=true]").wait_for(timeout=600000 if full_delay else 85000)
        prefix = [50] if portal else ["index"] if site == "mtl-novel" else []
        assert visited[before:] == [*prefix, *range(51, 101)], visited[before:]
        assert popup.locator("#count").inner_text() == "100 kept"
        with popup.expect_download() as saved:
            popup.locator("#txt").click()
        assert saved.value.suggested_filename.endswith("-51-100.txt")
        assert re.findall(r"Field note (\d+)\.", saved.value.path().read_text()) == [
            str(n) for n in range(51, 101)
        ]
        popup.locator("#first").fill("1")
        popup.locator("#last").fill("50")
        with popup.expect_download() as earlier:
            popup.locator("#txt").click()
        assert earlier.value.path().read_text() == txt
        print(f"From {start} exported exactly 51-100. First file unchanged.", flush=True)
        for content, message in (
            ("<h1>Too many requests</h1>", "limited access"),
            (chapter(101) + "<button>Unlock this chapter</button>", "locked"),
            (chapter(101, obstacle="wrong"), "No usable Next"),
        ):
            obstacles[101] = content
            reader.goto(address(101))
            popup.locator("#first").fill("101")
            popup.locator("#last").fill("102")
            popup.locator("#run").click()
            popup.get_by_text(re.compile(f"Paused.*{message}")).wait_for(timeout=12000)
            assert visited[-1] == 101
        # No saved ID for 102. Walk backwards on Fictionzone, or use the
        # chapter index on MTL-Novel when the current tab is the book page.
        if portal or site == "mtl-novel":
            popup.close()
            reader.goto(address(105) if portal else "https://mtl-novel.com/novel/the-journey/")
            popup = panel()
            popup.locator("#first").fill("103")
            popup.locator("#last").fill("104")
            before = len(visited)
            popup.locator("#run").click()
            popup.locator("#missing[data-ready=true]").wait_for(timeout=50000)
            assert visited[before:] == ([104, 103, 104] if portal else [103, 104])
        assert not unexpected, unexpected
        print("Rate limit, locked chapter and unrelated Next link all stopped.")
        ctx.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--site", choices=SITES)
    parser.add_argument("--full-delay", action="store_true")
    args = parser.parse_args()
    for site in [args.site] if args.site else SITES:
        run(args.output / site, site, full_delay=args.full_delay)
