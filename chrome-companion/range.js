import {bookAt, bookPrefix, chapterPage, cleanStored, readChapter, validRange} from './chapters.js';

// Each book owns one reader tab and one progress record across all windows.
const chapterPause = 5000;
const sampleDelay = 1000;
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const active = new Map();
const nextVisit = new Map();

// Reserve navigation slots across all tabs sharing a site. No parallel
// bursts when several books finish reading at the same time.
async function pace(job) {
  checkRunning(job);
  const now = Date.now();
  const at = Math.max(now, nextVisit.get(job.storage) || 0);
  nextVisit.set(job.storage, at + chapterPause);
  for (let left = at - now; left > 0; left = at - Date.now()) {
    await delay(Math.min(left, 1000));
    checkRunning(job);
  }
}

// Runs in the selected tab. Only use reader controls for this book.
function followChapter(page, step = 1) {
  if (location.origin !== page.origin || location.pathname !== page.path) return false;
  const controls = document.querySelectorAll(page.portal ? 'a[href], button, [role="button"]' : 'a[href]');
  for (const control of controls) {
    const labels = [control.innerText, control.getAttribute('aria-label'), control.title];
    const direction = step === 1 ? /^next(?:\s+chapter)?[\s›→»>]*$/i : /^[\s‹←«<]*prev(?:ious)?(?:\s+chapter)?$/i;
    const matches = labels.some(text => text && direction.test(text.trim()))
      || (page.site === 'fanmtl' && step === 1 && control.matches('a.chnav.next, a.nextchap'));
    if ((!matches && (page.portal || !control.relList?.contains(step === 1 ? 'next' : 'prev'))) ||
        !control.checkVisibility({checkOpacity: true, checkVisibilityCSS: true}) ||
        !control.getClientRects().length || control.matches(':disabled, [disabled], .disabled, [aria-disabled="true"]') ||
        control.closest('form, dialog, [role="dialog"], [hidden], [aria-hidden="true"], .adsbygoogle, [inert]')) continue;
    const link = control.closest('a');
    if (link) {
      if (!link.href || link.hasAttribute('download') || (link.target && link.target !== '_self')) continue;
      if (!URL.canParse(link.href)) continue;
      const url = new URL(link.href);
      if (url.origin !== page.origin || url.username || url.password || url.pathname === page.path) continue;
      if (page.portal) {
        const prefix = '/omniportal/fq/' + page.slug + '/';
        if (!url.pathname.startsWith(prefix) || !/^[a-zA-Z0-9_-]{1,64}\/?$/.test(url.pathname.slice(prefix.length))) continue;
      } else if (page.site === 'fanmtl') {
        if (url.pathname !== '/novel/' + page.slug + '_' + (page.number + 1) + '.html') continue;
      } else if (page.site === 'grisianovel') {
        if (url.pathname.replace(/\/$/, '') !== '/novel/' + page.slug + '/chapters/' + (page.number + 1)) continue;
      } else {
        const path = url.pathname.match(/^\/novel\/([^/]+)\/chapter-(\d{1,6})(?:-[^/]*)?\/?$/i);
        if (!path || path[1] !== page.slug || Number(path[2]) !== page.number + 1) continue;
      }
    }
    control.click();
    return true;
  }
  return false;
}

// Runs in the selected tab. Re-check the location just before leaving it.
// Use a numeric route only on sites whose chapter number is the entire ID.
function openStart(page, number, previousId) {
  if (location.origin !== page.origin || location.pathname !== page.path) return 'changed';
  const book = '/novel/' + page.slug;
  const open = (path, result = 'chapter') => {
    location.assign(page.origin + path);
    return result;
  };
  switch (page.site) {
    case 'freewebnovel': return open(book + '/chapter-' + number);
    case 'fanmtl': return open(book + '_' + number + '.html');
    case 'grisianovel': return open(book + '/chapters/' + number);
  }
  // MTL-Novel needs a title suffix. Fictionzone uses opaque IDs which
  // cannot be derived from the chapter number.
  for (const link of document.querySelectorAll('a[href]')) {
    if (!URL.canParse(link.href) || link.closest('[disabled],[aria-disabled="true"],.locked,[inert]')) continue;
    const url = new URL(link.href);
    if (url.origin !== page.origin || url.username || url.password || url.pathname === page.path) continue;
    if (page.site === 'mtl-novel') {
      const match = url.pathname.match(/^\/novel\/([^/]+)\/chapter-(\d+)(?:-[^/]*)?\/?$/);
      if (match && match[1] === page.slug && Number(match[2]) === number) return open(url.pathname);
    } else if (page.portal) {
      const match = url.pathname.match(/^\/omniportal\/fq\/(\d+)\/[a-zA-Z0-9_-]{1,64}\/?$/);
      if (!match || match[1] !== page.slug) continue;
      const heading = link.innerText.trim().match(/^(?:chapter\s*)?#?\s*(\d+)\b(?!\.\d)/i);
      if (heading && Number(heading[1]) === number) return open(url.pathname);
    }
  }
  if (page.site === 'mtl-novel' && page.number) return open(book + '/', 'index');
  if (page.portal && previousId && previousId !== page.chapterId && /^[a-zA-Z0-9_-]{1,64}$/.test(previousId)) {
    return open('/omniportal/fq/' + page.slug + '/' + previousId, 'previous');
  }
  return 'missing';
}

function checkRunning(job) {
  if (job.stopped) throw new Error('Stopped. Your kept chapters are available.');
}

async function inject(job, func, ...args) {
  checkRunning(job);
  const [frame] = await chrome.scripting.executeScript({target: {tabId: job.tabId}, func, args});
  return frame?.result;
}

async function report(job, message, running = true) {
  const {origin, slug, first, last, tabId, through} = job;
  const state = {origin, slug, first, last, tabId, through, message, running, storage: job.storage};
  await chrome.storage.session.set({['progress/' + bookPrefix(job)]: state});
  const text = running ? String(through - first + 1) : through === last ? 'OK' : '!';
  await chrome.action.setBadgeText({tabId, text}).catch(() => {});
}

// Wait for both the route and the translated text to settle. Loading a
// chapter can briefly show its new heading over the previous chapter's text.
async function settledChapter(job, expected, previous, bodies, allowIndex = false) {
  let sample;
  for (let attempt = 0; attempt < 30; attempt++) {
    if (attempt) await delay(sampleDelay);
    checkRunning(job);
    const tab = await chrome.tabs.get(job.tabId);
    const page = tab.url && bookAt(tab.url);
    if (tab.status === 'loading' || page?.path === previous) continue;
    if (!page || page.origin !== job.origin || page.slug !== job.slug || (!allowIndex && !chapterPage(page))) {
      throw new Error('The tab left this book. Open its next readable chapter to resume.');
    }
    const row = await inject(job, readChapter, page, true);
    if (row?.blocked) throw new Error(row.blocked);
    if (allowIndex && !chapterPage(page)) return {page};
    if (!row || (expected && row.number !== expected)) {
      sample = null;
      continue;
    }
    if (row.title === sample?.title && page.path === sample.path && row.body === sample.body) {
      if (bodies.has(row.body.replace(/\s+/g, ' ').trim())) throw new Error('The site repeated chapter text. Check chapter ' + row.number + '.');
      return {page, row};
    }
    sample = {path: page.path, title: row.title, body: row.body};
  }
  throw new Error(expected ? 'Could not confirm chapter ' + expected + '. Open it to resume.' : 'Open a fully loaded, readable chapter first.');
}

async function findStart(job, target) {
  let current = await settledChapter(job, null, null, new Set(), true);
  // Reuse the exact ID at the end of an earlier Fictionzone range. If the
  // chapter list is closed, only one Next click is needed to continue.
  let previousId;
  if (current.page.portal && target > 1 && current.row?.number !== target) {
    const key = bookPrefix(job) + (target - 1);
    const previous = (await chrome.storage.local.get(key))[key];
    if (previous?.number === target - 1) previousId = previous.chapterId;
  }
  while (current.row?.number !== target) {
    const {page, row} = current;
    await report(job, 'Finding chapter ' + target + (row ? ' from chapter ' + row.number : '') + '…');
    await pace(job);
    const result = await inject(job, openStart, page, target, previousId || null);
    previousId = null;
    if (result === 'changed') throw new Error('The tab changed. Reopen this book to resume.');
    if (result === 'chapter') return settledChapter(job, target, page.path, new Set());
    if (result === 'previous') {
      current = await settledChapter(job, target - 1, page.path, new Set());
      continue;
    }
    if (result === 'index') {
      current = await settledChapter(job, null, page.path, new Set(), true);
      if (chapterPage(current.page)) throw new Error('Could not open the chapter list.');
      await delay(chapterPause);
      continue;
    }
    // An Omniportal reader may show only its neighbours. Walk in the
    // required direction without storing any chapter outside the range.
    const step = Math.sign(target - row?.number);
    if (row && page.portal) {
      await delay(chapterPause);
      await pace(job);
      if (await inject(job, followChapter, page, step)) {
        current = await settledChapter(job, row.number + step, page.path, new Set());
        continue;
      }
    }
    throw new Error('Could not locate chapter ' + target + '. Open it in this tab and resume.');
  }
  return current;
}

async function collectRange(job) {
  const prefix = bookPrefix(job);
  const keys = Array.from({length: job.last - job.first + 1}, (_, i) => prefix + (job.first + i));
  const saved = await chrome.storage.local.get(keys);
  const ids = new Map(), bodies = new Set();
  for (const chapter of Object.values(saved)) if (chapter.chapterId) ids.set(chapter.chapterId, chapter.number);
  const remember = row => {
    const body = row.body.replace(/\s+/g, ' ').trim();
    if (bodies.has(body)) throw new Error('Repeated text at chapter ' + row.number + '. Check the saved pages.');
    bodies.add(body);
    if (row.chapterId) ids.set(row.chapterId, row.number);
  };
  await chrome.storage.local.set({['range/' + prefix]: {first: job.first, last: job.last}});
  await report(job, 'Checking the current chapter…');
  let start = job.first;
  while (start <= job.last && saved[prefix + start]) {
    remember(cleanStored(saved[prefix + start]));
    job.through = start;
    start++;
  }
  if (start > job.last) return;
  let currentPage = await findStart(job, start);
  while (true) {
    const {page, row} = currentPage;
    const key = prefix + row.number;
    if ((saved[key] && saved[key].chapterId !== row.chapterId) ||
        (ids.has(row.chapterId) && ids.get(row.chapterId) !== row.number)) {
      throw new Error('Conflicting chapter IDs at chapter ' + row.number + '. Check the book.');
    }
    remember(row);
    checkRunning(job);
    await chrome.storage.local.set({[key]: row});
    job.through = row.number;
    if (row.number === job.last) return;
    const expected = row.number + 1;
    await report(job, 'Kept through chapter ' + row.number + '. Next is ' + expected + '.');
    await delay(chapterPause);
    await pace(job);
    const current = await inject(job, readChapter, page, true);
    if (current?.blocked) throw new Error(current.blocked);
    if (current?.number !== row.number || current.body !== row.body) {
      throw new Error('The chapter changed while reading. Check it and resume.');
    }
    if (!await inject(job, followChapter, page)) {
      throw new Error('No usable Next button. Open chapter ' + expected + ' to resume.');
    }
    currentPage = await settledChapter(job, expected, page.path, bodies);
  }
}

chrome.runtime.onMessage.addListener((request, sender, reply) => {
  if (sender.url !== chrome.runtime.getURL('popup.html')) return;
  if (request.action === 'reload') {
    if (active.size) return reply({error: 'Finish or stop all collections before reloading.'});
    reply({ok: true});
    chrome.runtime.reload();
    return;
  }
  const book = bookAt(request.address);
  const key = book && bookPrefix(book);
  if (request.action === 'stop') {
    const job = active.get(key);
    if (job) job.stopped = true;
    reply({ok: true});
    return;
  }
  if (request.action !== 'start') return;
  const {tabId, first, last} = request;
  if (book?.manual) {
    reply({error: 'This site supports open chapters only.'});
    return;
  }
  if (!Number.isInteger(tabId) || !book || !validRange(first, last)) {
    reply({error: 'Choose 1 to 1,000 chapters.'});
    return;
  }
  if (active.has(key) || [...active.values()].some(job => job.tabId === tabId)) {
    reply({error: 'This book or tab is already collecting. Use a different book in another tab.'});
    return;
  }
  const job = {tabId, origin: book.origin, storage: book.storage, slug: book.slug, first, last, through: first - 1};
  active.set(key, job);
  reply({ok: true});
  collectRange(job)
    .then(() => 'Complete. Click Save TXT for one file.', error => 'Paused. ' + error.message)
    .then(message => {
      active.delete(key);
      return report(job, message, false);
    });
});

// Never restart navigation automatically after a worker or browser restart.
chrome.storage.session.get(null).then(states => {
  for (const [key, state] of Object.entries(states)) {
    if (key.startsWith('progress/') && state.running && !active.has(bookPrefix(state))) {
      report(state, 'Interrupted. Choose Collect range to resume.', false);
    }
  }
});
