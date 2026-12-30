// The editor of a message: one editable block, no library. It sends its text to the program half a second after the last key and whenever the program asks (mm.flush).
(() => {
  const text = document.getElementById('text'), bar = document.getElementById('bar'), link = document.getElementById('link'), address = document.getElementById('address');
  let timer = 0, isChanged = false, range = null, sending = Promise.resolve();
  document.execCommand('defaultParagraphSeparator', false, 'div');
  document.execCommand('styleWithCSS', false, true);

  const post = (path, body, type) => fetch(path, { method: 'POST', body, headers: { 'Content-Type': type || 'text/html' } });
  const send = number => {
    clearTimeout(timer);
    timer = 0;
    const own = isChanged ? 1 : 0;
    // One after the other: an older text must never arrive last.
    sending = sending.then(() => post(`text?n=${number}&own=${own}`, text.innerHTML)).catch(() => { });
    return sending;
  };
  const changed = () => {
    isChanged = true;
    text.classList.toggle('empty', !text.textContent.trim() && !text.querySelector('img,li,table'));
    clearTimeout(timer);
    timer = setTimeout(() => send(0), 500);
  };
  const state = () => {
    for (const button of bar.querySelectorAll('[data-state]')) {
      let on = false;
      try { on = document.queryCommandState(button.dataset.do); } catch { }
      button.classList.toggle('on', on);
      button.setAttribute('aria-pressed', on);
    }
  };
  const remember = () => {
    const now = getSelection();
    if (now.rangeCount && text.contains(now.anchorNode)) range = now.getRangeAt(0).cloneRange();
  };
  const back = () => {
    text.focus();
    if (!range) return;
    const now = getSelection();
    now.removeAllRanges();
    now.addRange(range);
  };

  const run = (command, value) => { back(); document.execCommand(command, false, value); changed(); state(); };
  const openLink = () => {
    remember();
    const at = getSelection().anchorNode, known = (at?.nodeType === 1 ? at : at?.parentElement)?.closest?.('a');
    if (known && text.contains(known)) {
      range = document.createRange();
      range.selectNodeContents(known);
    }
    address.value = known?.getAttribute('href') || '';
    link.classList.add('open');
    address.focus();
    address.select();
  };
  const closeLink = () => { link.classList.remove('open'); back(); };
  link.addEventListener('submit', e => {
    e.preventDefault();
    let to = address.value.trim();
    link.classList.remove('open');
    if (!to) { run('unlink'); return; }
    if (!/^[a-z]+:/i.test(to)) to = (to.includes('@') && !to.includes('/') ? 'mailto:' : 'https://') + to;
    if (!/^(https?|mailto):/i.test(to)) return;
    back();
    if (getSelection().isCollapsed) {
      const made = document.createElement('a');
      made.href = to;
      made.textContent = address.value.trim();
      document.execCommand('insertHTML', false, made.outerHTML);
      changed();
    } else run('createLink', to);
  });
  address.addEventListener('keydown', e => { if (e.key === 'Escape') closeLink(); });

  bar.addEventListener('mousedown', e => e.preventDefault());
  bar.addEventListener('click', e => {
    const button = e.target.closest('button');
    if (!button) return;
    if (button.dataset.do === 'link') openLink();
    else if (button.dataset.do === 'picture') { remember(); post('picture', ''); }
    else if (button.dataset.do === 'quote') run('formatBlock', document.queryCommandValue('formatBlock') === 'blockquote' ? 'div' : 'blockquote');
    else run(button.dataset.do);
  });
  text.addEventListener('input', changed);
  document.addEventListener('selectionchange', () => { if (document.activeElement === text) { remember(); state(); } });
  text.addEventListener('keydown', e => {
    if (!(e.ctrlKey || e.metaKey) || e.altKey) return;
    if (e.key.toLowerCase() === 'k') { e.preventDefault(); openLink(); }
    else if (e.key === 'Enter') { e.preventDefault(); send(0).then(() => post('send', '')); }
  });
  // A click below the text goes to its end.
  document.getElementById('page').addEventListener('mousedown', e => { if (e.target.id === 'page') { e.preventDefault(); text.focus(); } });
  text.addEventListener('click', e => {
    const to = e.target.closest?.('a');
    if (!to) return;
    e.preventDefault();
    if (e.ctrlKey || e.metaKey) location.href = to.href;
  });

  // Pictures go into the text, everything else to the attachments.
  const take = files => {
    for (const file of files) {
      if (/^image\/(png|jpeg|gif|webp|bmp)$/.test(file.type) && file.size < 8e6) {
        const reader = new FileReader();
        reader.onload = () => { back(); document.execCommand('insertHTML', false, `<img src="${reader.result}">`); changed(); };
        reader.readAsDataURL(file);
      } else post('file?name=' + encodeURIComponent(file.name), file, file.type || 'application/octet-stream');
    }
  };
  text.addEventListener('paste', e => {
    const files = [...e.clipboardData.files];
    // A table of a spreadsheet comes as a picture as well: then the text counts.
    if (!files.length || e.clipboardData.types.includes('text/html')) return;
    e.preventDefault();
    remember();
    take(files);
  });
  const over = isOver => document.body.classList.toggle('over', isOver);
  addEventListener('dragover', e => { if (e.dataTransfer.types.includes('Files')) { e.preventDefault(); over(true); } });
  addEventListener('dragleave', e => { if (!e.relatedTarget) over(false); });
  addEventListener('drop', e => {
    over(false);
    if (!e.dataTransfer.files.length) return;
    e.preventDefault();
    take([...e.dataTransfer.files]);
  });

  const load = async () => {
    text.innerHTML = await (await fetch('text')).text();
    text.classList.toggle('empty', !text.textContent.trim() && !text.querySelector('img,li,table'));
  };
  window.mm = {
    flush: number => send(number),
    load,
    insert: html => { back(); document.execCommand('insertHTML', false, html); changed(); },
    focus: () => {
      text.focus();
      const now = getSelection();
      now.removeAllRanges();
      const start = document.createRange();
      start.setStart(text, 0);
      now.addRange(start);
      remember();
    }
  };
  addEventListener('pagehide', () => { if (timer) navigator.sendBeacon(`text?n=0&own=1`, new Blob([text.innerHTML], { type: 'text/html' })); });
  load().then(() => post('ready', ''));
})();
