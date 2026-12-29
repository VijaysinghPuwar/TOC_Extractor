// Executed in the isolated world of an already loaded, user-selected tab.
// No navigation, requests, cookies or page scripts.
export function readChapter(page, checking = false, allowSelection = false) {
  // A tab may navigate between tabs.query and executeScript.
  if (location.origin !== page.origin || location.pathname !== page.path) return null;
  // A complete HTML chapter is readable while slow ads are still loading.
  if (document.readyState !== 'complete' && !(page.html && document.readyState === 'interactive')) return null;
  const visible = el => el.checkVisibility({checkOpacity: true, checkVisibilityCSS: true}) && el.getClientRects().length > 0;
  const clean = text => text.replace(/[\u200b-\u200d\u2060\ufeff]/g, '').trim();
  const split = text => clean(text).split('\n').map(line => line.trim()).filter(Boolean);
  const blocked = reason => checking ? {blocked: reason} : null;
  const lines = split(document.body.innerText);

  const found = page.content.map(selector => [...document.querySelectorAll(selector)].filter(visible)).find(list => list.length) || [];
  const boxes = page.halves ? found : found.slice(0, 1);
  // innerText omits hidden prose. Never change the reader's document.
  let story = boxes.flatMap(box => split(box.innerText));

  const numbered = /\bchapter\s*#?\s*(\d+)\b(?!\.\d)/i;
  const label = [...document.querySelectorAll(page.headings)]
    .find(el => visible(el) && /\bchapter\s*#?\s*\d+/i.test(el.innerText));
  const heading = label ? split(label.innerText) : [];
  const at = Math.max(0, heading.findIndex(line => numbered.test(line)));
  let title = label ? heading[at] : 'Chapter ' + page.number;
  // Fictionzone's URL has an opaque ID. Only the visible heading numbers the chapter.
  const number = Number(title.match(numbered)?.[1]);
  const matches = Number.isInteger(number) && (page.portal || page.number === number);
  if (page.halves && heading[at + 1]) {
    // GrisiaNovel shows "BOOK · CHAPTER 2" above the chapter's name.
    const name = heading.slice(at + 1).join(' ');
    title = Number(name.match(numbered)?.[1]) === number ? name : 'Chapter ' + number + ': ' + name;
  }

  // Site notices replace or surround a chapter. When this chapter is on the
  // page, its title and story may use the same words, such as "Access Denied".
  const readable = !!label && matches && story.join('\n').length >= 100;
  const own = new Set(readable ? [...story, ...heading] : []);
  const around = lines.filter(line => !own.has(line));
  // Breadcrumbs and links can repeat the chapter's title.
  const top = limit => {
    let size = 0;
    return lines.filter(line => (size += line.length + 1) - line.length <= limit)
      .filter(line => !own.has(line) && !(readable && numbered.test(line))).join('\n');
  };
  const pageTitle = readable ? '' : document.title;
  if (/just a moment|verify you are human|performing security verification|checking your browser/i.test(pageTitle)
      || document.querySelector('form#challenge-form, #challenge-running') || (!readable && document.querySelector('.cf-turnstile'))
      || /verify you are human|performing security verification|checking your browser/i.test(top(600))) {
    return blocked('Site verification required. Complete the check yourself before resuming.');
  }
  if (/too many requests|rate limit(?:ed| exceeded)|access denied|error (?:1015|1020)|429 Too Many Requests/i.test(pageTitle + '\n' + top(500))) {
    return blocked('The site limited access. Wait until the site allows reading again.');
  }
  const lock = /unlock (?:this|the) chapter|chapter is locked/i;
  const login = /(?:log ?in|sign in|register) to (?:read|continue|unlock|access|view)/i;
  // Characters log in to things too. A notice inside the story is a control,
  // starts with the request or mentions reading on.
  const storyLogin = /^(?:please )?(?:log ?in|sign in|register) to|(?:log ?in|sign in|register) to \w+ (?:reading|more|this chapter|the (?:full|rest|next|chapter))/i;
  const controls = boxes.flatMap(box => [...box.querySelectorAll('a, button, [role="button"]')]).filter(visible);
  if (lines.some(line => lock.test(line)) || around.some(line => login.test(line))
      || story.some(line => login.test(line) && storyLogin.test(line)) || controls.some(el => login.test(el.innerText))) {
    return blocked('This chapter is locked or requires sign-in.');
  }
  if (!page.chapterId && !page.number) return null;
  const selection = allowSelection && page.selectable && !boxes.length && window.getSelection();
  if (!boxes.length && !selection) return null;
  if (checking && !label) return null;
  if (!matches) return null;
  if (selection) story = split(selection.toString());

  // Remove each ad as a block. An ad can span several lines.
  for (const ad of boxes.flatMap(box => [...box.querySelectorAll('div[id^="pf-"],div[id^="bg-ssp-"],nav,aside,button,.adsbygoogle,.chapter-ad,.guide-message')])) {
    const block = visible(ad) ? split(ad.innerText) : [];
    for (let i = 0; block.length && i + block.length <= story.length;) {
      if (block.every((line, k) => story[i + k] === line)) story.splice(i, block.length);
      else i++;
    }
  }
  // Some sites cut every paragraph short for visitors they do not trust.
  if (story.length >= 10 && story.filter(line => line.endsWith('…')).length > story.length / 2) {
    return blocked('The site shortened this chapter. Reload the page and check that you can read the full text.');
  }
  // FanMTL appends promotions to story paragraphs, sometimes after dialogue.
  // Only remove a complete ad at a sentence boundary. Keep source credits.
  const promotion = /(?:^|(?<=[.!?…"'”’\]])\s+)(?:Read this novel at|Get faster updates on|Follow the newest chapters on|Read the latest chapters at|Visit|New chapters come out on|This chapter is updated first at|Enjoying the story\? Read on at) n[o\u043e]velping(?:\.com| \. com|\(\.\)com| dot com)?(?: for the (?:full chapter|best experience)| first)?\.$/iu;
  let body = story.filter(line => !/^advertisement$/i.test(line) && !(page.portal && line === 'ad'))
    .map(line => {
      if (page.site === 'fanmtl') return line.replace(promotion, '');
      if (page.site !== 'freewebnovel') return line;
      return line.replace(/(\s+)(\S{1,40})$/u, (whole, _, tag) =>
        tag.normalize('NFKC').toLowerCase() === 'freewebnovel.com' ? '' : whole);
    }).filter(Boolean).join('\n');
  if (body.startsWith(title + '\n')) body = body.slice(title.length + 1);
  if (body.length < 100 || title.length > 300 || body.length > 500000 || number < 1 || number > 100000) return null;
  return {number, title, body, chapterId: page.chapterId};
}

// html: the server sends the whole chapter, so reading need not wait for ads.
// halves: a chapter is split between containers around an ad.
const sites = {
  'fictionzone.net': {
    site: 'fictionzone', portal: true, storage: 'fictionzone/fq',
    content: ['.chapter-content-refresh__body', '.chapter-text'], headings: '.chapter-article-title, .hdr-chapter',
  },
  'freewebnovel.com': {
    site: 'freewebnovel', storage: 'book', html: true,
    content: ['div#article', 'div.txt'], headings: 'span.chapter, h1, h2, .chapter-title',
  },
  'fanmtl.com': {
    site: 'fanmtl', storage: 'fanmtl', html: true,
    content: ['#chapter-article .chapter-content'], headings: '#chapter-article .titles h2, #chapter-article h2',
  },
  'mtl-novel.com': {
    site: 'mtl-novel', storage: 'mtl-novel', html: true,
    content: ['#chapter-reader #chapter-par'], headings: '#chapter-reader h1.main-title',
  },
  'grisianovel.com': {
    site: 'grisianovel', storage: 'grisianovel', selectable: true, halves: true,
    content: ['.reader-doc .override-author-css'], headings: '.reader-doc h1',
  },
  'novelping.com': {
    site: 'novelping', storage: 'novelping', selectable: true, manual: true,
    content: ['#chapter-content', '.chapter-content', '#chapter-container', '.chapter-body', 'main article'],
    headings: 'h1, h2, .chapter-title',
  },
};

export function bookAt(address) {
  if (!URL.canParse(address)) return null;
  const url = new URL(address);
  if (url.username || url.password || url.protocol !== 'https:' || url.port) return null;
  const {origin, pathname: path} = url;
  const host = url.hostname.replace(/^www\.(?=fanmtl\.com$|freewebnovel\.com$)/, '');
  if (!Object.hasOwn(sites, host)) return null;
  const info = sites[host];
  if (info.portal) {
    const match = path.match(/^\/omniportal\/fq\/(\d{1,24})(?:\/([a-zA-Z0-9_-]{1,64}))?\/?$/);
    return match && {...info, origin, path, slug: match[1], chapterId: match[2] || null};
  }
  let match;
  switch (info.site) {
    case 'fanmtl':
      match = path.match(/^\/novel\/([a-z0-9][a-z0-9-]{0,179})(?:_(\d{1,6}))?\.html$/i);
      break;
    case 'grisianovel':
      match = path.match(/^\/novel\/([a-z0-9][a-z0-9-]{0,179})(?:\/chapters(?:\/(\d{1,6}))?)?\/?$/i);
      break;
    case 'novelping':
      match = path.match(/^\/book\/([a-z0-9][a-z0-9-]{0,179})(?:\/(?:chapter-)?(\d{1,6})(?:-[^/]*)?)?\/?$/i);
      break;
    default:
      match = path.match(/^\/novel\/([a-z0-9][a-z0-9-]{0,179})(?:\/chapter-(\d{1,6})(?:-[^/]*)?)?\/?$/i);
  }
  return match && {...info, origin, path, slug: match[1], number: Number(match[2]) || null};
}

export function chapterPage(page) {
  return !!(page?.chapterId || page?.number);
}

// Keep keys compatible with earlier single-chapter exports.
export function bookPrefix(page) {
  return page.storage + '/' + page.slug + '/';
}

export function validRange(first, last) {
  return Number.isInteger(first) && Number.isInteger(last) && first >= 1 && last <= 100000 && first <= last && last - first < 1000;
}

export function cleanStored(row) {
  // Earlier Fictionzone exports included the placeholder between paragraphs.
  if (row.chapterId && /^ad$/m.test(row.body)) {
    return {...row, body: row.body.split('\n').filter(line => line !== 'ad').join('\n')};
  }
  return row;
}

// Compare chapters by their words. Large books are compared often, so keep
// the result for as long as the chapter itself.
const words = new WeakMap();
export function chapterText(row) {
  if (!words.has(row)) words.set(row, row.body.replace(/\s+/g, ' ').trim());
  return words.get(row);
}

export function selectRange(chapters, first, last) {
  if (!validRange(first, last)) {
    return {error: 'Choose a range of 1 to 1,000 chapters.', rows: []};
  }
  const missing = [], rows = [], seen = new Set();
  for (let n = first; n <= last; n++) {
    const row = chapters.get(n);
    if (!row) {
      const start = n;
      while (n < last && !chapters.has(n + 1)) n++;
      missing.push(start === n ? String(n) : start + '–' + n);
      continue;
    }
    const key = chapterText(row);
    if (seen.has(key)) return {error: 'Repeated chapter text at ' + n + '. Check the saved pages.', rows};
    seen.add(key);
    rows.push(row);
  }
  return {rows, error: missing.length ? 'Missing ' + missing.slice(0, 8).join(', ') + (missing.length > 8 ? '…' : '') : null};
}
