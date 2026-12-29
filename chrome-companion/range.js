import {bookAt, bookPrefix, chapterPage, chapterText, cleanStored, readChapter, validRange} from './chapters.js';

// Each book owns one reader tab and one progress record across all windows.
const chapterPause = 5000;
const sampleDelay = 1000;
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const active = new Map();
const nextVisit = new Map();

// Pause in short steps so Stop takes effect within a second.
async function wait(job, until) {
  checkRunning(job);
  for (let left = until - Date.now(); left > 0; left = until - Date.now()) {
    await delay(Math.min(left, 500));
    checkRunning(job);
  }
}

const rest = job => wait(job, Date.now() + chapterPause);

// Reserve navigation slots across all tabs sharing a site. No parallel
// bursts when several books finish reading at the same time.
async function pace(job) {
  checkRunning(job);
  const at = Math.max(Date.now(), nextVisit.get(job.storage) || 0);
  nextVisit.set(job.storage, at + chapterPause);
  await wait(job, at);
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
  if (job.stopped) throw new Error('Stopped.');
}

async function inject(job, func, ...args) {
  checkRunning(job);
  // Each function checks the page itself. Waiting for Chrome's idle signal
  // would hold up Stop on a page that never finishes loading.
  const [frame] = await chrome.scripting.executeScript({target: {tabId: job.tabId}, func, args, injectImmediately: true});
  return frame?.result;
}

async function report(job, message, running = true) {
  const {origin, slug, first, last, tabId, through} = job;
  const state = {origin, slug, first, last, tabId, through, message, running, storage: job.storage};
  await chrome.storage.session.set({['progress/' + bookPrefix(job)]: state});
  await badge(job, running ? String(through - first + 1) : through === last ? 'OK' : '!');
}

function badge({tabId}, text) {
  return chrome.action.setBadgeText({tabId, text}).catch(() => {});
}

// Say what happened and which chapter to open. Chrome's own messages name
// tab and frame numbers.
function explain({message}, job) {
  const next = job.through + 1;
  if (/^No tab with id/.test(message)) return 'The reading tab was closed. Open chapter ' + next + ' to resume.';
  if (/showing error page/.test(message)) return 'The page did not load. Check your connection, then open chapter ' + next + ' to resume.';
  return message;
}

// Wait for both the route and the translated text to settle. Loading a
// chapter can briefly show its new heading over the previous chapter's text.
async function settledChapter(job, expected, previous, bodies, allowIndex = false) {
  let sample, repeated;
  for (let attempt = 0; attempt < 30; attempt++) {
    if (attempt) await delay(sampleDelay);
    checkRunning(job);
    const tab = await chrome.tabs.get(job.tabId);
    const page = tab.url && bookAt(tab.url);
    if (previous && page?.path === previous) continue;
    // Chrome clears a tab's badge whenever it opens another page.
    await badge(job, String(job.through - job.first + 1));
    if (tab.status === 'loading' && !(page?.html && chapterPage(page))) continue;
    if (!page || page.origin !== job.origin || page.slug !== job.slug || (!allowIndex && !chapterPage(page))) {
      throw new Error('The tab left this book. Open its next readable chapter to resume.');
    }
    // A page can reload while it is being read. Look again once it settles.
    const row = await inject(job, readChapter, page, true).catch(error => {
      if (/was removed/.test(error.message)) return null;
      throw error;
    });
    if (row?.blocked) throw new Error(row.blocked);
    if (allowIndex && !chapterPage(page)) return {page};
    if (!row || (expected && row.number !== expected)) {
      sample = null;
      continue;
    }
    if (row.title === sample?.title && page.path === sample.path && row.body === sample.body) {
      if (!bodies.has(chapterText(row))) return {page, row};
      repeated = row.number;
    }
    sample = {path: page.path, title: row.title, body: row.body};
  }
  if (repeated) throw new Error('The site repeated chapter text. Check chapter ' + repeated + '.');
  throw new Error(expected ? 'Could not confirm chapter ' + expected + '. Open it to resume.' : 'Open a fully loaded, readable chapter first.');
}

async function findStart(job, target, bodies) {
  // Text left over from the page just read is never the next chapter's.
  const known = (number, row) => new Set([...number === target ? bodies : [], ...row ? [chapterText(row)] : []]);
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
    if (result === 'chapter') return settledChapter(job, target, page.path, known(target, row));
    if (result === 'previous') {
      current = await settledChapter(job, target - 1, page.path, known(target - 1, row));
      continue;
    }
    if (result === 'index') {
      current = await settledChapter(job, null, page.path, new Set(), true);
      if (chapterPage(current.page)) throw new Error('Could not open the chapter list.');
      await rest(job);
      continue;
    }
    // An Omniportal reader may show only its neighbours. Walk in the
    // required direction without storing any chapter outside the range.
    const step = Math.sign(target - row?.number);
    if (row && page.portal) {
      await rest(job);
      await pace(job);
      if (await inject(job, followChapter, page, step)) {
        current = await settledChapter(job, row.number + step, page.path, known(row.number + step, row));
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
  const ids = new Map(), bodies = new Set(), kept = new Set();
  for (let n = job.first; n <= job.last; n++) {
    const row = saved[prefix + n];
    if (!row) continue;
    if (row.chapterId) ids.set(row.chapterId, n);
    // Read a chapter again if it was saved with another chapter's text.
    const text = chapterText(cleanStored(row));
    if (bodies.has(text)) continue;
    bodies.add(text);
    kept.add(n);
  }
  const missingFrom = n => {
    while (kept.has(n)) n++;
    return n;
  };
  await chrome.storage.local.set({['range/' + prefix]: {first: job.first, last: job.last}});
  let target = missingFrom(job.first);
  job.through = target - 1;
  if (target > job.last) return;
  await report(job, 'Checking the current chapter…');
  let currentPage = await findStart(job, target, bodies);
  while (true) {
    const {page, row} = currentPage;
    const key = prefix + row.number;
    if ((saved[key] && saved[key].chapterId !== row.chapterId) ||
        (ids.has(row.chapterId) && ids.get(row.chapterId) !== row.number)) {
      throw new Error('Conflicting chapter IDs at chapter ' + row.number + '. Check the book.');
    }
    if (bodies.has(chapterText(row))) throw new Error('Repeated text at chapter ' + row.number + '. Check the saved pages.');
    bodies.add(chapterText(row));
    if (row.chapterId) ids.set(row.chapterId, row.number);
    checkRunning(job);
    await chrome.storage.local.set({[key]: row});
    target = missingFrom(row.number + 1);
    job.through = target - 1;
    if (target > job.last) return;
    await report(job, 'Next: chapter ' + target);
    await rest(job);
    // Skip chapters which are already on this device.
    if (target > row.number + 1) {
      currentPage = await findStart(job, target, bodies);
      continue;
    }
    await pace(job);
    const current = await inject(job, readChapter, page, true);
    if (current?.blocked) throw new Error(current.blocked);
    if (current?.number !== row.number || current.body !== row.body) {
      throw new Error('The chapter changed while reading. Check it and resume.');
    }
    if (!await inject(job, followChapter, page)) {
      throw new Error('No usable Next button for chapter ' + target + '. The book may end here or skip a number. Open chapter ' +
        target + ' to resume, or set Last to ' + row.number + '.');
    }
    currentPage = await settledChapter(job, target, page.path, bodies);
  }
}

// NovelPing excludes its books from automated tools, so the reader turns
// every page. Keep each chapter they open in the chosen tab.
const reading = new Map();

async function keepOpened(tabId) {
  const key = 'watch/' + tabId;
  const state = (await chrome.storage.session.get(key))[key];
  if (!state) return;
  const {url} = await chrome.tabs.get(tabId);
  const page = url && bookAt(url);
  if (!chapterPage(page) || bookPrefix(page) !== state.prefix) {
    reading.delete(tabId);
    // Chrome hides the address once the tab leaves the site.
    if (!url) await chrome.storage.session.remove(key);
    return;
  }
  if (reading.get(tabId) === page.path) return;
  reading.set(tabId, page.path);
  const here = () => reading.get(tabId) === page.path;
  const last = (await chrome.storage.local.get(state.prefix + state.last))[state.prefix + state.last];
  let message = 'Could not read this chapter. Wait for the full text, then click Keep this chapter.';
  try {
    await badge({tabId}, '…');
    let sample;
    for (let attempt = 0; attempt < 30; attempt++) {
      if (attempt) await delay(sampleDelay);
      if (!here()) return;
      const row = await inject({tabId}, readChapter, page, true).catch(error => {
        if (/was removed/.test(error.message)) return null;
        throw error;
      });
      if (!here()) return;
      if (row?.blocked) {
        message = row.blocked;
        break;
      }
      // The new heading can appear over the previous chapter's text.
      const settled = row && row.title === sample?.title && row.body === sample.body
        && !(last && last.number !== row.number && chapterText(last) === chapterText(row));
      sample = row;
      if (!settled) continue;
      await chrome.storage.local.set({[state.prefix + row.number]: row});
      if (!here()) return;
      await chrome.storage.session.set({[key]: {prefix: state.prefix, last: row.number}});
      return await badge({tabId}, String(row.number));
    }
    await chrome.storage.session.set({[key]: {...state, message}});
    await badge({tabId}, '!');
  } finally {
    if (here()) reading.delete(tabId);
  }
}

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.url || change.status) keepOpened(tabId).catch(() => {});
});

async function watch(tabId, prefix) {
  reading.delete(tabId);
  await chrome.storage.session.set({['watch/' + tabId]: {prefix}});
  await keepOpened(tabId);
}

async function unwatch(tabId) {
  reading.delete(tabId);
  await chrome.storage.session.remove('watch/' + tabId);
  await badge({tabId}, '');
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
  // Waking the worker is enough. It marks interrupted collections on startup.
  if (request.action === 'wake') {
    reply({ok: true});
    return;
  }
  if (book?.manual && (request.action === 'watch' || request.action === 'unwatch')) {
    (request.action === 'watch' ? watch(request.tabId, key) : unwatch(request.tabId)).catch(() => {});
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
    .then(() => 'Complete.', error => job.stopped ? 'Stopped.' : 'Paused. ' + explain(error, job))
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
