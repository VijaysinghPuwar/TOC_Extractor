import {bookAt, bookPrefix, chapterPage, cleanStored, readChapter, selectRange, validRange} from './chapters.js';
import {formatText, prepareExport} from './export.js';
import {setupOptions} from './options.js';
import {setupUpdates} from './updates.js';

const el = id => document.getElementById(id);
const tabs = await chrome.tabs.query({active: true, currentWindow: true});
const active = tabs[0];
const book = active?.url && bookAt(active.url);
const chapters = new Map();
let busy = false;
const prefix = book && bookPrefix(book);
const onChapter = chapterPage(book);
const rangeKey = 'range/' + prefix;
const progressKey = 'progress/' + prefix;
const watchKey = 'watch/' + active?.id;
let getOptions;
let customRange = false;
let progress;
let watching = false;
const priorAccess = book && await chrome.permissions.contains({origins: [book.origin + '/*']});

function keptRange() {
  return [Math.min(...chapters.keys()), Math.max(...chapters.keys())];
}

function useKeptRange() {
  customRange = false;
  [el('first').value, el('last').value] = chapters.size ? keptRange() : [book.number || 1, ''];
}

function refresh() {
  const first = el('first').valueAsNumber, last = el('last').valueAsNumber;
  const running = progress?.running;
  // While following Next the worker already checks each row. Validate the
  // entire selection once it stops, rather than comparing the book per page.
  const {rows, error} = running ? {rows: [], error: 'Collecting'} : selectRange(chapters, first, last);
  const locked = busy || running;
  const valid = validRange(first, last);
  const readable = !book.manual && valid;
  el('controls').hidden = !!book.manual;
  // Without a range to collect, there is nothing to set or save yet.
  el('file').hidden = !!book.manual && !chapters.size;
  el('run').hidden = !!running;
  el('stop').hidden = !running;
  el('run').disabled = busy || !readable || !error;
  el('run').textContent = readable ? 'Collect range ' + first + '–' + last : 'Collect range';
  // A complete range needs no message about how the last run ended.
  el('progress').textContent = error && progress?.message || '';
  el('kept').hidden = !chapters.size;
  el('count').textContent = chapters.size + ' kept';
  el('missing').dataset.ready = String(!error);
  el('missing').textContent = running ? (progress.through - first + 1) + ' of ' + (last - first + 1) + ' chapters'
    : !valid && Number.isNaN(last) ? ''
    : error || (first === last ? 'Chapter ' + first + ' ready' : rows.length + ' chapters ready');
  el('result').hidden = !el('missing').textContent;
  const [lowest, highest] = keptRange();
  el('auto').hidden = locked || !customRange || !chapters.size || (first === lowest && last === highest);
  el('first').disabled = el('last').disabled = locked || (!!book.manual && !chapters.size);
  const bar = document.querySelector('progress');
  bar.hidden = !valid;
  bar.max = Math.max(1, last - first + 1) || 1;
  bar.value = running ? progress.through - first + 1 : rows.length;
  el('single').disabled = locked || !onChapter;
  el('batch').disabled = locked;
  el('watch').textContent = watching ? 'Stop keeping chapters' : 'Keep chapters as I read';
  el('watch').dataset.on = String(watching);
  el('forget').disabled = locked;
  el('txt').disabled = locked || !!error;
  el('options').disabled = !!locked;
  el('updates').disabled = busy;
  return {first, last, rows, error};
}

function showProgress(state) {
  if (!state || state.storage !== book.storage || state.slug !== book.slug) return;
  progress = state;
  if (state.running) {
    customRange = true;
    el('first').value = state.first;
    el('last').value = state.last;
  }
  refresh();
}

function showWatch(state) {
  watching = state?.prefix === prefix;
  el('status').textContent = watching && state.message || '';
  refresh();
}

async function rangeAction(action) {
  const {first, last} = refresh();
  el('status').textContent = '';
  // The worker's first report shows Stop. Ignore a second click until then.
  if (action === 'start') el('run').disabled = true;
  try {
    const reply = await chrome.runtime.sendMessage({action, tabId: active.id, address: book.origin + book.path, first, last});
    if (reply.error) {
      refresh();
      el('status').textContent = reply.error;
    } else if (action === 'stop' && progress?.running) {
      el('progress').textContent = 'Stopping…';
    }
  } catch {
    refresh();
    el('status').textContent = 'Reload Open Chapters in chrome://extensions, then reopen this popup.';
  }
}

async function collect(batch) {
  busy = true;
  progress = null;
  refresh();
  el('status').textContent = 'Checking…';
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
      el('status').textContent = kept + ' kept. Leave this open until the check finishes.';
    }
    if (!batch) {
      el('status').textContent = current
        ? 'Chapter ' + current + (unchanged ? ' was already kept.' : ' kept.')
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

async function save() {
  const {first, last, rows, error} = refresh();
  if (error || busy) return;
  const {storyOnly, askWhere, rules} = getOptions();
  busy = true;
  refresh();
  el('status').textContent = '';
  let url;
  try {
    const {chapters: output} = prepareExport(rows, rules, storyOnly);
    const blob = new Blob([formatText(output, storyOnly)], {type: 'text/plain;charset=utf-8'});
    url = URL.createObjectURL(blob);
    const filePrefix = book.portal ? 'fictionzone-fq-' : book.site === 'freewebnovel' ? '' : book.site + '-';
    const filename = filePrefix + book.slug + '-' + first + '-' + last + '.txt';
    if (askWhere) {
      if (!chrome.downloads) throw new Error('Open TXT options and grant downloads access to use Save As.');
      await chrome.downloads.download({url, filename, saveAs: true});
    } else {
      const file = document.createElement('a');
      file.href = url;
      file.download = filename;
      file.click();
    }
    el('status').textContent = 'Download started.';
  } catch (error) {
    el('status').textContent = /cancel/i.test(error.message) ? 'Save canceled. Your chapters are still here.' : error.message;
  } finally {
    if (url) setTimeout(() => URL.revokeObjectURL(url), 30000);
    busy = false;
    refresh();
  }
}

setupUpdates();
if (!book) {
  el('book').textContent = 'Open a book first';
} else {
  el('book').textContent = book.portal ? 'Fictionzone · ' + book.slug : book.slug.replace(/-/g, ' ').replace(/\b\w/g, c => c.toUpperCase());
  el('book').title = el('book').textContent;
  el('help').hidden = el('watch').hidden = !book.manual;
  // Fictionzone's address does not include the chapter's number.
  const showChapter = page => {
    el('source').textContent = page?.origin === book.origin && page.slug === book.slug && page.number
      ? 'On chapter ' + page.number : '';
  };
  showChapter(book);
  chrome.tabs.onUpdated.addListener((id, change) => {
    if (id === active.id && change.url) showChapter(bookAt(change.url));
  });
  // Subscribe before reading the keys so the last chapter cannot arrive
  // between taking the snapshot and opening the popup.
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area === 'session' && changes[progressKey]) {
      if (changes[progressKey].newValue) showProgress(changes[progressKey].newValue);
      else {
        progress = null;
        refresh();
      }
    }
    if (area === 'session' && changes[watchKey]) showWatch(changes[watchKey].newValue);
    if (area !== 'local') return;
    let changed = false;
    for (const [key, change] of Object.entries(changes)) {
      if (!key.startsWith(prefix)) continue;
      changed = true;
      if (change.newValue) {
        const row = cleanStored(change.newValue);
        chapters.set(row.number, row);
      } else if (change.oldValue) {
        chapters.delete(change.oldValue.number);
      }
    }
    if (changed && !busy && !progress?.running) {
      if (!customRange) useKeptRange();
      refresh();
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
  const state = (await chrome.storage.session.get(progressKey))[progressKey];
  if (state?.running || (state && customRange && state.first === Number(el('first').value) && state.last === Number(el('last').value))) {
    showProgress(state);
    // Chrome can end the worker, for example while the computer sleeps. A
    // message starts it again and corrects a collection shown as running.
    if (state.running) chrome.runtime.sendMessage({action: 'wake'}).catch(() => {});
  }
  el('run').onclick = () => rangeAction('start');
  el('stop').onclick = () => rangeAction('stop');
  el('watch').onclick = () => rangeAction(watching ? 'unwatch' : 'watch');
  el('single').onclick = () => collect(false);
  el('batch').onclick = () => collect(true);
  getOptions = await setupOptions(book, () => {
    const first = el('first').valueAsNumber, last = el('last').valueAsNumber;
    return [...chapters.values()].filter(row => row.number >= first && row.number <= last)
      .sort((a, b) => a.number - b.number);
  });
  el('txt').onclick = save;
  el('forget').onclick = async event => {
    // A double-click is one decision. Clearing needs a second one.
    if (event.detail > 1) return;
    if (el('forget').textContent !== 'Confirm clear') {
      el('forget').textContent = 'Confirm clear';
      setTimeout(() => { el('forget').textContent = 'Clear book'; }, 4000);
      return;
    }
    await chrome.storage.local.remove([rangeKey, ...[...chapters.keys()].map(n => prefix + n)]);
    await chrome.storage.session.remove(progressKey);
    chapters.clear();
    progress = null;
    useKeptRange();
    el('forget').textContent = 'Clear book';
    el('status').textContent = 'Book cleared.';
    refresh();
  };
  showWatch((await chrome.storage.session.get(watchKey))[watchKey]);
  document.querySelector('main').hidden = false;
}
