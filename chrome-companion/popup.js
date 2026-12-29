import {bookAt, bookPrefix, chapterPage, cleanStored, readChapter, selectRange, validRange} from './chapters.js';

const el = id => document.getElementById(id);
const tabs = await chrome.tabs.query({active: true, currentWindow: true});
const active = tabs[0];
const book = active?.url && bookAt(active.url);
const chapters = new Map();
let busy = false;
const prefix = book && bookPrefix(book);
const onChapter = chapterPage(book);
const rangeKey = 'range/' + prefix;
let customRange = false;
let progress;
const priorAccess = book && await chrome.permissions.contains({origins: [book.origin + '/*']});

function useKeptRange() {
  customRange = false;
  el('first').value = chapters.size ? Math.min(...chapters.keys()) : book.number || 1;
  el('last').value = chapters.size ? Math.max(...chapters.keys()) : '';
}

function refresh() {
  const first = el('first').valueAsNumber, last = el('last').valueAsNumber;
  const running = progress?.running;
  // While following Next the worker already checks each row. Validate the
  // entire selection once it stops, rather than comparing the book per page.
  const {rows, error} = running ? {rows: [], error: 'Collecting'} : selectRange(chapters, first, last);
  const locked = busy || running;
  const readable = !book.manual && validRange(first, last);
  el('controls').hidden = !!book.manual;
  el('run').hidden = !!running;
  el('stop').hidden = !running;
  el('run').disabled = busy || !readable || !error;
  el('run').textContent = readable ? 'Collect range ' + first + '–' + last : 'Collect range';
  el('progress').textContent = progress?.message || '';
  el('count').textContent = chapters.size + ' kept on this device';
  el('missing').dataset.ready = String(!error);
  el('missing').textContent = running ? (progress.through - first + 1) + ' of ' + (last - first + 1) + ' chapters'
    : !chapters.size && !readable ? (book.manual ? 'Keep a chapter to enable Save TXT.' : 'Enter the first and last chapter numbers.')
    : error || (first === last ? 'Chapter ' + first + ' ready to download.' : rows.length + ' chapters ready to download.');
  el('auto').hidden = !customRange || !chapters.size;
  el('auto').disabled = locked;
  el('first').disabled = el('last').disabled = locked || (!!book.manual && !chapters.size);
  const bar = document.querySelector('progress');
  bar.max = Math.max(1, last - first + 1) || 1;
  bar.value = running ? progress.through - first + 1 : rows.length;
  el('single').disabled = locked || !onChapter;
  el('batch').disabled = locked;
  el('forget').disabled = locked || !chapters.size;
  el('txt').disabled = el('bundle').disabled = locked || !!error;
  return {first, last, rows, error};
}

function showProgress(state) {
  if (state?.origin !== book.origin || state.slug !== book.slug) return;
  progress = state;
  if (state.running) {
    customRange = true;
    el('first').value = state.first;
    el('last').value = state.last;
  }
  refresh();
}

async function rangeAction(action) {
  const {first, last} = refresh();
  el('status').textContent = '';
  try {
    const reply = await chrome.runtime.sendMessage({action, tabId: active.id, address: book.origin + book.path, first, last});
    if (reply.error) el('status').textContent = reply.error;
    else if (action === 'stop') el('progress').textContent = 'Stopping…';
  } catch {
    el('status').textContent = 'Reload Open Chapters in chrome://extensions, then reopen this popup.';
  }
}

async function collect(batch) {
  busy = true;
  progress = null;
  refresh();
  el('status').textContent = 'Checking loaded chapters…';
  let kept = 0, skipped = 0, unchanged = 0, current;
  let releasePermission;
  try {
    let targets;
    if (batch) {
      const origin = book.origin + '/*';
      const permission = {origins: [origin]};
      if (!await chrome.permissions.request(permission)) {
        el('status').textContent = 'Access was declined. You can still keep the current chapter.';
        return;
      }
      if (!priorAccess) releasePermission = permission;
      const pattern = book.portal ? '/omniportal/fq/' + book.slug + '/*'
        : book.site === 'grisianovel' ? '/novel/' + book.slug + '/chapters/*'
        : book.site === 'novelping' ? '/book/' + book.slug + '/*'
        : book.site === 'fanmtl' ? '/novel/' + book.slug + '_*.html*' : '/novel/' + book.slug + '/chapter-*';
      targets = await chrome.tabs.query({currentWindow: true, url: book.origin + pattern});
    } else {
      targets = [await chrome.tabs.get(active.id)];
    }
    const numbers = new Map();
    for (const row of chapters.values()) if (row.chapterId) numbers.set(row.chapterId, row.number);
    for (const tab of targets) {
      const page = tab.url && bookAt(tab.url);
      if (!chapterPage(page) || page.origin !== book.origin || page.slug !== book.slug) continue;
      if (tab.discarded || tab.status !== 'complete') { skipped++; continue; }
      let data;
      try {
        const results = await chrome.scripting.executeScript({target: {tabId: tab.id}, func: readChapter, args: [page, false, !batch]});
        data = results[0]?.result;
      } catch { skipped++; continue; }
      if (!data) { skipped++; continue; }
      const {number, chapterId} = data;
      const prior = chapters.get(number);
      if (book.portal) {
        if ((prior && prior.chapterId !== chapterId) || (numbers.has(chapterId) && numbers.get(chapterId) !== number)) {
          el('status').textContent = 'Conflicting chapter numbers. Check the heading and address of chapter ' + number + '.';
          return;
        }
        numbers.set(chapterId, number);
      }
      current = number;
      if (prior?.body === data.body && prior.title === data.title) { unchanged++; continue; }
      await chrome.storage.local.set({[prefix + number]: data});
      chapters.set(number, data);
      kept++;
      el('status').textContent = 'Kept ' + kept + '. Keep this panel open until the check finishes.';
    }
    if (!batch) {
      el('status').textContent = current
        ? 'Chapter ' + current + (unchanged ? ' was already kept.' : ' kept on this device.')
        : book.selectable ? 'Select the full chapter text on the page and click Keep this chapter again.'
        : 'Could not read this chapter. Wait until the full text is visible and try again.';
    } else {
      const summary = [];
      if (kept) summary.push(kept + ' added or updated.');
      if (unchanged) summary.push(unchanged + ' already kept.');
      if (skipped) summary.push(skipped + ' unreadable, locked or loading.');
      el('status').textContent = summary.join(' ') || 'Open chapter tabs from this book in this window first.';
    }
  } catch (error) {
    el('status').textContent = 'Could not finish. ' + error.message;
  } finally {
    if (releasePermission) await chrome.permissions.remove(releasePermission).catch(() => {});
    busy = false;
    if (!customRange) useKeptRange();
    refresh();
  }
}

function save(asBook) {
  const {first, last, rows, error} = refresh();
  if (error) return;
  const data = asBook
    ? JSON.stringify({format: book.format, slug: book.slug, first, last, chapters: rows})
    : rows.map(row => row.title + '\n\n' + row.body).join('\n\n' + '-'.repeat(40) + '\n\n') + '\n';
  const file = document.createElement('a');
  const blob = new Blob([data], {type: asBook ? 'application/octet-stream' : 'text/plain;charset=utf-8'});
  if (asBook && blob.size > 16 * 1024 * 1024) {
    el('status').textContent = 'Desktop imports are limited to 16 MB. Choose a shorter range or use Save TXT for the full text.';
    return;
  }
  file.href = URL.createObjectURL(blob);
  const filePrefix = book.portal ? 'fictionzone-fq-' : book.site === 'freewebnovel' ? '' : book.site + '-';
  file.download = filePrefix + book.slug + '-' + first + '-' + last + (asBook ? '.tocbook' : '.txt');
  file.click();
  setTimeout(() => URL.revokeObjectURL(file.href), 30000);
  el('status').textContent = asBook ? 'Open the downloaded .tocbook with Import from Chrome in TOC Extractor.' : 'Check Chrome Downloads for ' + file.download;
}

if (!book) {
  el('book').textContent = 'Open a book first';
} else {
  el('book').textContent = book.portal ? 'Fictionzone · ' + book.slug : book.slug.replace(/-/g, ' ').replace(/\b\w/g, c => c.toUpperCase());
  el('book').title = el('book').textContent;
  el('source').textContent = book.chapterId ? 'One chapter or a range in this tab'
    : book.number ? 'Current tab · Chapter ' + book.number : 'Book page';
  if (book.manual) {
    el('help').textContent = 'NovelPing supports open chapters only. Open the chapters in this window, then click Collect open tabs.';
  } else {
    if (!book.portal) {
      chrome.tabs.onUpdated.addListener((id, change) => {
        if (id !== active.id || !change.url) return;
        const page = bookAt(change.url);
        el('source').textContent = page?.origin === book.origin && page.slug === book.slug && page.number
          ? 'Current tab · Chapter ' + page.number : 'Reopen the extension on a chapter page.';
      });
    }
    el('help').textContent = 'Choose First and Last from anywhere in this book. Click Collect range and leave this tab open.';
    el('last').placeholder = 'e.g. 50';
  }
  // Subscribe before reading the keys so the last chapter cannot arrive
  // between taking the snapshot and opening the popup.
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area === 'session' && changes.progress) showProgress(changes.progress.newValue);
    if (area !== 'local') return;
    for (const [key, change] of Object.entries(changes)) {
      if (key.startsWith(prefix) && change.newValue) {
        const row = cleanStored(change.newValue);
        chapters.set(row.number, row);
      }
    }
  });
  // Avoid transferring every saved book into the popup on each click.
  const keys = chrome.storage.local.getKeys && await chrome.storage.local.getKeys();
  const stored = await chrome.storage.local.get(keys ? keys.filter(key => key === rangeKey || key.startsWith(prefix)) : null);
  for (const [key, row] of Object.entries(stored)) {
    if (key.startsWith(prefix)) chapters.set(row.number, cleanStored(row));
  }
  if (stored[rangeKey] && (chapters.size || !book.manual)) {
    customRange = true;
    el('first').value = stored[rangeKey].first;
    el('last').value = stored[rangeKey].last;
  } else {
    useKeptRange();
  }
  for (const id of ['first', 'last']) el(id).oninput = async () => {
    progress = null;
    customRange = true;
    const {first, last} = refresh();
    if (Number.isInteger(first) && Number.isInteger(last)) {
      await chrome.storage.local.set({[rangeKey]: {first, last}});
    }
  };
  el('auto').onclick = async () => {
    progress = null;
    useKeptRange();
    refresh();
    await chrome.storage.local.remove(rangeKey);
  };
  const {progress: state} = await chrome.storage.session.get('progress');
  if (state?.running || (state && customRange && state.first === Number(el('first').value) && state.last === Number(el('last').value))) {
    showProgress(state);
  }
  el('run').onclick = () => rangeAction('start');
  el('stop').onclick = () => rangeAction('stop');
  el('single').onclick = () => collect(false);
  el('batch').onclick = () => collect(true);
  el('txt').onclick = () => save(false);
  el('bundle').onclick = () => save(true);
  el('forget').onclick = async () => {
    if (el('forget').textContent !== 'Confirm clear') {
      el('forget').textContent = 'Confirm clear';
      setTimeout(() => { el('forget').textContent = 'Clear book'; }, 4000);
      return;
    }
    await chrome.storage.local.remove([rangeKey, ...[...chapters.keys()].map(n => prefix + n)]);
    chapters.clear();
    progress = null;
    useKeptRange();
    el('forget').textContent = 'Clear book';
    el('status').textContent = 'Local chapters cleared. Downloaded files are unchanged.';
    refresh();
  };
  refresh();
  document.querySelector('main').hidden = false;
}
