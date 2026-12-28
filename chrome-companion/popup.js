import {bookAt, readChapter, selectRange} from './chapters.js';

const el = id => document.getElementById(id);
const tabs = await chrome.tabs.query({active: true, currentWindow: true});
const active = tabs[0];
const book = active?.url && bookAt(active.url);
const chapters = new Map();
let busy = false;
const prefix = 'book/' + book?.slug + '/';
const priorAccess = book && await chrome.permissions.contains({origins: [book.origin + '/*']});

function refresh() {
  const first = el('first').valueAsNumber, last = el('last').valueAsNumber;
  const {rows, error} = selectRange(chapters, first, last);
  el('count').textContent = chapters.size + ' kept on this device';
  el('missing').textContent = error || rows.length + ' chapters ready to export.';
  const bar = document.querySelector('progress');
  bar.max = Math.max(1, last - first + 1) || 1;
  bar.value = rows.length;
  el('single').disabled = busy || !book.number;
  el('batch').disabled = busy;
  el('forget').disabled = busy || !chapters.size;
  el('txt').disabled = el('bundle').disabled = busy || !!error;
  return {first, last, rows, error};
}

async function collect(batch) {
  busy = true;
  refresh();
  el('status').textContent = 'Checking loaded chapters…';
  let kept = 0, skipped = 0;
  let releasePermission;
  try {
    let targets = [active];
    if (batch) {
      const origin = book.origin + '/*';
      const permission = {origins: [origin]};
      if (!await chrome.permissions.request(permission)) {
        el('status').textContent = 'Access was declined. You can still keep the current chapter.';
        return;
      }
      if (!priorAccess) releasePermission = permission;
      targets = await chrome.tabs.query({currentWindow: true, url: book.origin + '/novel/' + book.slug + '/chapter-*'});
    }
    for (const tab of targets) {
      if (tab.discarded || tab.status !== 'complete') { skipped++; continue; }
      let row;
      try {
        const results = await chrome.scripting.executeScript({target: {tabId: tab.id}, func: readChapter});
        row = results[0]?.result;
      } catch { skipped++; continue; }
      if (!row || row.slug !== book.slug || row.number !== bookAt(tab.url)?.number) { skipped++; continue; }
      if (chapters.get(row.number)?.body === row.body) continue;
      const {number, title, body} = row;
      const data = {number, title, body};
      await chrome.storage.local.set({[prefix + number]: data});
      chapters.set(number, data);
      kept++;
      el('status').textContent = 'Kept ' + kept + '. Keep this panel open until the check finishes.';
    }
    el('status').textContent = 'Added or updated ' + kept + '. ' + (skipped
      ? skipped + ' unreadable, locked or loading. Open those pages normally before trying again.'
      : 'Only readable chapters from this book are kept.');
  } catch (error) {
    el('status').textContent = 'Could not finish. ' + error.message;
  } finally {
    if (releasePermission) await chrome.permissions.remove(releasePermission).catch(() => {});
    busy = false;
    refresh();
  }
}

function save(asBook) {
  const {first, last, rows, error} = refresh();
  if (error) return;
  const data = asBook
    ? JSON.stringify({format: 'toc-open-1', slug: book.slug, first, last, chapters: rows})
    : rows.map(row => row.title + '\n\n' + row.body).join('\n\n' + '-'.repeat(40) + '\n\n') + '\n';
  const file = document.createElement('a');
  file.href = URL.createObjectURL(new Blob([data], {type: asBook ? 'application/octet-stream' : 'text/plain;charset=utf-8'}));
  file.download = book.slug + '-' + first + '-' + last + (asBook ? '.tocbook' : '.txt');
  file.click();
  setTimeout(() => URL.revokeObjectURL(file.href), 30000);
  el('status').textContent = asBook ? 'Open the downloaded .tocbook with Import from Chrome in TOC Extractor.' : 'Exported ' + rows.length + ' chapters.';
}

if (!book) {
  el('book').textContent = 'Open a book first';
} else {
  el('book').textContent = book.slug.replace(/-/g, ' ').replace(/\b\w/g, c => c.toUpperCase());
  el('source').textContent = book.number ? 'Current tab · Chapter ' + book.number : 'Book page · Select open chapter tabs below.';
  const stored = await chrome.storage.local.get(null);
  for (const [key, row] of Object.entries(stored)) {
    if (key.startsWith(prefix)) chapters.set(row.number, row);
  }
  for (const id of ['first', 'last']) el(id).oninput = refresh;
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
    await chrome.storage.local.remove([...chapters.keys()].map(n => prefix + n));
    chapters.clear();
    el('forget').textContent = 'Clear book';
    el('status').textContent = 'Local chapters cleared. Downloaded files are unchanged.';
    refresh();
  };
  refresh();
  document.querySelector('main').hidden = false;
}
