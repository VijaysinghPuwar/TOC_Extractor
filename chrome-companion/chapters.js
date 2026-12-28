// Executed in the isolated world of an already loaded, user-selected tab.
// No navigation, requests, cookies or page scripts.
export function readChapter() {
  if (!['https://freewebnovel.com', 'https://www.freewebnovel.com'].includes(location.origin)) return null;
  const visible = el => el.checkVisibility({checkOpacity: true, checkVisibilityCSS: true}) && el.getClientRects().length > 0;
  const clean = text => text.replace(/[\u200b-\u200d\u2060\ufeff]/g, '').trim();
  const match = location.pathname.match(/^\/novel\/([a-z0-9-]+)\/chapter-(\d+)(?:-[^/]*)?\/?$/i);
  if (!match || document.readyState !== 'complete') return null;
  const box = [...document.querySelectorAll('div#article, div.txt')].find(visible);
  if (!box || /just a moment|verify you are human|performing security verification/i.test(document.title)
      || document.querySelector('form#challenge-form, #challenge-running, .cf-turnstile')) return null;
  if (/unlock (?:this|the) chapter|chapter is locked|(?:log|sign) in to (?:read|continue|unlock|access)/i.test(document.body.innerText)) return null;

  const number = Number(match[2]);
  const label = [...document.querySelectorAll('span.chapter, h1, h2, .chapter-title')]
    .find(el => visible(el) && /\bchapter\s*#?\s*\d+/i.test(el.innerText));
  const title = label ? clean(label.innerText).split('\n')[0] : 'Chapter ' + number;
  if (Number(title.match(/\bchapter\s*#?\s*(\d+)/i)?.[1]) !== number) return null;
  // innerText omits hidden prose. Never change the reader's document.
  let body = clean(box.innerText);
  for (const ad of box.querySelectorAll('div[id^="pf-"],div[id^="bg-ssp-"],nav,aside,button,.adsbygoogle')) {
    if (!visible(ad)) continue;
    const text = clean(ad.innerText);
    if (text) body = body.split('\n').filter(line => line.trim() !== text).join('\n');
  }
  body = body.split('\n').map(line => line.trim()).filter(Boolean)
    .filter(line => !/^advertisement$/i.test(line))
    .map(line => line.replace(/(\s+)(\S{1,40})$/u, (whole, _, tag) =>
      tag.normalize('NFKC').toLowerCase() === 'freewebnovel.com' ? '' : whole)).join('\n');
  if (body.startsWith(title + '\n')) body = body.slice(title.length + 1);
  if (body.length < 100 || title.length > 300 || body.length > 500000 || number < 1 || number > 100000) return null;
  return {slug: match[1], number, title, body};
}

export function bookAt(address) {
  const url = new URL(address);
  if (!/^https:\/\/(?:www\.)?freewebnovel\.com$/.test(url.origin)) return null;
  const match = url.pathname.match(/^\/novel\/([a-z0-9-]+)(?:\/chapter-(\d+)(?:-[^/]*)?)?\/?$/i);
  return match ? {slug: match[1], number: Number(match[2]) || null, origin: url.origin} : null;
}

export function selectRange(chapters, first, last) {
  if (!Number.isInteger(first) || !Number.isInteger(last) || first < 1 || last > 100000 || first > last || last - first >= 1000) {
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
