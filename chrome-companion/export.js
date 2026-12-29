// Transform copies. A reader can change the rules and export the same saved
// chapters again without visiting the site.
export function phrases(text) {
  const items = text.split(/\r?\n/).map(line => line.trim()).filter(Boolean);
  return [...new Set(items)].sort((a, b) => b.length - a.length);
}

export function repeatedLines(rows) {
  const counts = new Map();
  for (const row of rows) {
    const lines = new Set(row.body.split('\n').map(line => line.trim()));
    for (const line of lines) {
      if (line.length < 3 || line.length > 180 || !/\p{L}/u.test(line)) continue;
      counts.set(line, (counts.get(line) || 0) + 1);
    }
  }
  return [...counts].filter(([, count]) => count >= 2)
    .sort((a, b) => b[1] - a[1]).slice(0, 10);
}

function matcher(rules) {
  const words = phrases(rules.text);
  if (!words.length) return null;
  if (words.length > 100 || rules.text.length > 8000) {
    throw new Error('Use up to 100 phrases and 8,000 characters per site.');
  }
  const patterns = words.map(word => {
    const literal = word.replace(/[.*+?^{}()|[\]\\$]/g, '\\$&');
    if (rules.wholeLines) return literal;
    const left = /^[\p{L}\p{N}_]/u.test(word) ? '(?<![\\p{L}\\p{N}_])' : '';
    const right = /[\p{L}\p{N}_]$/u.test(word) ? '(?![\\p{L}\\p{N}_])' : '';
    return left + literal + right;
  });
  const alternatives = '(?:' + patterns.join('|') + ')';
  return new RegExp(rules.wholeLines ? '^' + alternatives + '$' : alternatives, 'giu');
}

// Readers sometimes split the number and title across two lines. Only
// compare complete opening lines with this chapter's heading.
function withoutHeading(body, row) {
  const normalize = value => value.normalize('NFKC').trim().replace(/\s+/g, ' ').toLowerCase();
  const prefix = /^(?:chapter|ch\.?)\s*#?\s*(\d+)\b(?!\.\d)\s*[:.\-–—]?\s*/i;
  const title = normalize(row.title);
  const subtitle = title.replace(prefix, '');
  const lines = body.split('\n');
  let start = 0;
  while (start < lines.length && start < 3) {
    const line = normalize(lines[start]);
    const match = line.match(prefix);
    if (line && line !== title && !(subtitle && line === subtitle) &&
        !(match && Number(match[1]) === row.number &&
          (!line.slice(match[0].length) || line.slice(match[0].length) === subtitle))) break;
    start++;
  }
  return lines.slice(start).join('\n').trim();
}

export function prepareExport(rows, rules, storyOnly = false) {
  const pattern = matcher(rules);
  let removed = 0, example;
  const seen = new Set();
  const chapters = rows.map(row => {
    let body = row.body;
    if (pattern) {
      body = body.split('\n').map(line => {
        const clean = line.replace(pattern, () => {
          removed++;
          return '';
        });
        if (clean === line) return line;
        const result = clean.trim().replace(/[ \t]{2,}/g, ' ').replace(/\s+([,.;!?])/g, '$1');
        example ??= {number: row.number, before: line, after: result};
        return result;
      }).filter(Boolean).join('\n').trim();
    }
    if (storyOnly) body = withoutHeading(body, row);
    const key = body.replace(/\s+/g, ' ').trim();
    if (!key) {
      throw new Error('Too little text left in chapter ' + row.number + '. Check your cleanup rules.');
    }
    if (seen.has(key)) throw new Error('Cleanup produced repeated text at chapter ' + row.number + '. Check your rules.');
    seen.add(key);
    return {...row, body};
  });
  return {chapters, removed, example};
}

export function formatText(chapters, storyOnly) {
  if (storyOnly) return chapters.map(row => row.body).join('\n\n') + '\n';
  return chapters.map(row => row.title + '\n\n' + row.body).join('\n\n' + '-'.repeat(40) + '\n\n') + '\n';
}
