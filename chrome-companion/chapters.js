// Executed in the isolated world of an already loaded, user-selected tab.
// No navigation, requests, cookies or page scripts.
export function readChapter(page, checking = false, allowSelection = false) {
  // A tab may navigate between tabs.query and executeScript.
  if (location.origin !== page.origin || location.pathname !== page.path || document.readyState !== 'complete') return null;
  const visible = el => el.checkVisibility({checkOpacity: true, checkVisibilityCSS: true}) && el.getClientRects().length > 0;
  const clean = text => text.replace(/[\u200b-\u200d\u2060\ufeff]/g, '').trim();
  const findVisible = selector => [...document.querySelectorAll(selector)].find(visible);
  const text = document.body.innerText;
  if (/just a moment|verify you are human|performing security verification|checking your browser/i.test(document.title)
      || document.querySelector('form#challenge-form, #challenge-running, .cf-turnstile')
      || /verify you are human|performing security verification|checking your browser/i.test(text.slice(0, 600))) {
    return checking ? {blocked: 'Site verification required. Complete the check yourself before resuming.'} : null;
  }
  if (/too many requests|rate limit(?:ed| exceeded)|access denied|error (?:1015|1020)|429 Too Many Requests/i.test(document.title + '\n' + text.slice(0, 500))) {
    return checking ? {blocked: 'The site limited access. Wait until the site allows reading again.'} : null;
  }
  if (/unlock (?:this|the) chapter|chapter is locked|(?:log ?in|sign in|register) to (?:read|continue|unlock|access|view)/i.test(text)) {
    return checking ? {blocked: 'This chapter is locked or requires sign-in.'} : null;
  }
  if (!page.chapterId && !page.number) return null;
  const box = page.content.map(findVisible).find(Boolean);
  const selection = allowSelection && page.selectable && !box && window.getSelection();
  if (!box && !selection) return null;

  const label = [...document.querySelectorAll(page.headings)]
    .find(el => visible(el) && /\bchapter\s*#?\s*\d+/i.test(el.innerText));
  if (checking && !label) return null;
  const title = label ? clean(label.innerText).split('\n')[0] : 'Chapter ' + page.number;
  // Fictionzone's URL has an opaque ID. Only the visible heading numbers the chapter.
  const number = Number(title.match(/\bchapter\s*#?\s*(\d+)\b(?!\.\d)/i)?.[1]);
  if (!Number.isInteger(number) || (!page.portal && page.number !== number)) return null;
  // innerText omits hidden prose. Never change the reader's document.
  let body = clean(box ? box.innerText : selection.toString());
  for (const ad of box?.querySelectorAll('div[id^="pf-"],div[id^="bg-ssp-"],nav,aside,button,.adsbygoogle,.chapter-ad,.guide-message') || []) {
    if (!visible(ad)) continue;
    const text = clean(ad.innerText);
    if (text) body = body.split('\n').filter(line => line.trim() !== text).join('\n');
  }
  // FanMTL appends promotions to story paragraphs, sometimes after dialogue.
  // Only remove a complete ad at a sentence boundary. Keep source credits.
  const promotion = /(?:^|(?<=[.!?…"'”’\]])\s+)(?:Read this novel at|Get faster updates on|Follow the newest chapters on|Read the latest chapters at|Visit|New chapters come out on|This chapter is updated first at|Enjoying the story\? Read on at) n[o\u043e]velping(?:\.com| \. com|\(\.\)com| dot com)?(?: for the (?:full chapter|best experience)| first)?\.$/iu;
  body = body.split('\n').map(line => line.trim())
    .filter(line => !/^advertisement$/i.test(line) && !(page.portal && line === 'ad'))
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

const sites = {
  'fictionzone.net': {
    site: 'fictionzone', portal: true, storage: 'fictionzone/fq', format: 'toc-open-fq-1',
    content: ['.chapter-content-refresh__body', '.chapter-text'], headings: '.chapter-article-title, .hdr-chapter',
  },
  'freewebnovel.com': {
    site: 'freewebnovel', storage: 'book', format: 'toc-open-1',
    content: ['div#article', 'div.txt'], headings: 'span.chapter, h1, h2, .chapter-title',
  },
  'fanmtl.com': {
    site: 'fanmtl', storage: 'fanmtl', format: 'toc-open-fanmtl-1',
    content: ['#chapter-article .chapter-content'], headings: '#chapter-article .titles h2, #chapter-article h2',
  },
  'mtl-novel.com': {
    site: 'mtl-novel', storage: 'mtl-novel', format: 'toc-open-mtl-1',
    content: ['#chapter-reader #chapter-par'], headings: '#chapter-reader h1.main-title',
  },
  'grisianovel.com': {
    site: 'grisianovel', storage: 'grisianovel', format: 'toc-open-grisia-1', selectable: true,
    content: ['[data-chapter-content]', '.chapter-content', '#chapter-content', '.reader-content', 'article .prose', 'main article'],
    headings: 'h1, h2, .chapter-title',
  },
  'novelping.com': {
    site: 'novelping', storage: 'novelping', format: 'toc-open-ping-1', selectable: true, manual: true,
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
    const key = row.body.replace(/\s+/g, ' ').trim();
    if (seen.has(key)) return {error: 'Repeated chapter text at ' + n + '. Check the saved pages.', rows};
    seen.add(key);
    rows.push(row);
  }
  return {rows, error: missing.length ? 'Missing ' + missing.slice(0, 8).join(', ') + (missing.length > 8 ? '…' : '') : null};
}
