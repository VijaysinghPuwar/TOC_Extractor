import {phrases, prepareExport, repeatedLines} from './export.js';

const el = id => document.getElementById(id);

export async function setupOptions(book, selected) {
  const ruleKey = 'cleanup/' + book.site;
  const stored = await chrome.storage.local.get([ruleKey, 'txtOptions']);
  let options = stored.txtOptions || {};
  let rules = stored[ruleKey] || {text: '', wholeLines: false};
  let rows = [], timer;

  function summary() {
    const labels = [options.storyOnly ? 'Story only' : 'With titles'];
    if (options.askWhere) labels.push('Save As');
    if (rules.text) labels.push('Cleanup on');
    el('summary').textContent = labels.join(' · ');
  }

  function draft() {
    return {text: el('phrases').value.trim(), wholeLines: el('wholeLines').checked};
  }

  function preview() {
    clearTimeout(timer);
    const result = el('preview');
    try {
      const {removed, example} = prepareExport(rows, draft(), el('storyOnly').checked);
      result.dataset.error = 'false';
      result.textContent = rows.length
        ? removed + ' matches in ' + rows.length + ' kept chapters.'
        : 'Keep chapters to preview matches.';
      if (example) {
        result.textContent += '\nBefore   ' + example.before + '\nAfter   ' + (example.after || '(line removed)');
      }
      return true;
    } catch (error) {
      result.dataset.error = 'true';
      result.textContent = error.message;
      return false;
    }
  }

  function close() {
    clearTimeout(timer);
    rows = [];
    el('preferences').hidden = true;
    el('reader').hidden = false;
    el('updates').hidden = false;
    el('options').focus();
  }

  el('options').onclick = () => {
    rows = selected();
    el('reader').hidden = true;
    el('updates').hidden = true;
    el('preferences').hidden = false;
    el('storyOnly').checked = !!options.storyOnly;
    el('askWhere').checked = !!options.askWhere;
    el('site').textContent = 'Cleanup · ' + new URL(book.origin).hostname.replace(/^www\./, '');
    el('phrases').value = rules.text;
    el('wholeLines').checked = rules.wholeLines;
    el('suggestions').open = false;
    const lines = el('lines');
    lines.replaceChildren();
    for (const [line, count] of repeatedLines(rows)) {
      const button = document.createElement('button');
      button.className = 'light';
      button.textContent = '+ ' + line + '  ·  ' + count + ' chapters';
      button.onclick = () => {
        const field = el('phrases');
        if (!phrases(field.value).includes(line)) field.value = (field.value.trim() + '\n' + line).trim();
        preview();
      };
      lines.append(button);
    }
    el('suggestions').hidden = !lines.childElementCount;
    preview();
  };
  el('reset').onclick = () => {
    el('phrases').value = '';
    preview();
  };
  el('phrases').oninput = () => {
    clearTimeout(timer);
    timer = setTimeout(preview, 220);
  };
  el('storyOnly').onchange = el('wholeLines').onchange = preview;
  el('cancel').onclick = close;
  el('apply').onclick = async () => {
    if (!preview()) return;
    const value = {storyOnly: el('storyOnly').checked, askWhere: el('askWhere').checked};
    const cleanup = draft();
    try {
      if (value.askWhere && !await chrome.permissions.request({permissions: ['downloads']})) {
        throw new Error('Allow Chrome downloads to choose a location, or turn off Ask where to save.');
      }
      await chrome.storage.local.set({txtOptions: value, [ruleKey]: cleanup});
      options = value;
      rules = cleanup;
      summary();
      close();
      el('status').textContent = 'TXT options saved.';
    } catch (error) {
      el('preview').dataset.error = 'true';
      el('preview').textContent = error.message;
    }
  };
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== 'local' || (!changes.txtOptions && !changes[ruleKey])) return;
    if (changes.txtOptions) options = changes.txtOptions.newValue || {};
    if (changes[ruleKey]) rules = changes[ruleKey].newValue || {text: '', wholeLines: false};
    summary();
  });
  summary();
  return () => ({...options, rules});
}
