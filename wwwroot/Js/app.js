import { sendToHost, onHostMessage } from './bridge.js';

const COMMANDS = [
    { cmd: '/copilot', desc: 'Open the embedded M365 Copilot browser window' },
    { cmd: '/contract', desc: 'Teach Copilot the Sedalyon code-block contract (add "show" to print it)' },
    { cmd: '/raw', desc: 'Show the last Copilot reply as raw markdown, unrendered' },
    { cmd: '/sln', desc: 'Pick a .sln, .slnx or .csproj to load into Roslyn ("folder" to pick a folder, or type a path)' },
    { cmd: '/context', desc: 'Attach a file, type or Type.Member to your next prompt; "remove N", "clear", or nothing to list' },
    { cmd: '/diff', desc: 'Show the staged changes as diffs, with Approve/Reject per file' },
    { cmd: '/apply', desc: 'Write approved changes to disk (a snapshot is kept for /undo)' },
    { cmd: '/approve', desc: 'Approve a staged file, or "all"' },
    { cmd: '/reject', desc: 'Hold back a staged file, or "all", from /apply' },
    { cmd: '/undo', desc: 'Restore the files from the last apply ("force" overwrites later edits)' },
    { cmd: '/redo', desc: 'Re-apply what the last /undo reverted ("force" overwrites later edits)' },
    { cmd: '/retry', desc: 'Ask Copilot to resend the blocks that failed, with the current files attached' },
    { cmd: '/model', desc: 'List Copilot\'s models; "/model think" or "/model 2" switches the current chat' },
    { cmd: '/settings', desc: 'Show settings; "autoapply on|off", "autosetmodel on|off", "solution clear"' },
    { cmd: '/clear', desc: 'Clear the terminal transcript' }
];

const activeStreams = new Map();
const input = document.getElementById('promptInput');
const transcript = document.getElementById('transcript');
const terminalBody = document.getElementById('terminalBody');
const slashMenu = document.getElementById('slashMenu');
const statusLeft = document.getElementById('statusLeft');
const hammer = document.getElementById('sedalyon-hammer');

let filteredCommands = [];
let selectedIndex = 0;

let strikeCount = 0;
const hammerBody = hammer.querySelector('#hammer-body');

function appendMessage(text, type) {
    const el = document.createElement('div');
    el.className = type === 'user' ? 'msg-user' : 'msg-system';
    el.textContent = text;
    transcript.appendChild(el);
    terminalBody.scrollTop = terminalBody.scrollHeight;
}

function createStreamMessage(id) {
    const el = document.createElement('div');
    el.className = 'msg-system streaming';
    transcript.appendChild(el);
    activeStreams.set(id, el);
    terminalBody.scrollTop = terminalBody.scrollHeight;
    return el;
}

function closeSlashMenu() {
    slashMenu.classList.remove('open');
    filteredCommands = [];
    selectedIndex = 0;
}

function applyCommand(cmd) {
    input.value = `${cmd} `;
    closeSlashMenu();
    input.focus();
}

function updateActiveItem() {
    const items = slashMenu.querySelectorAll('.slash-item');
    items.forEach((item, i) => {
        item.classList.toggle('active', i === selectedIndex);
    });
    items[selectedIndex]?.scrollIntoView({ block: 'nearest' });
}

function renderSlashMenu(filter) {
    filteredCommands = COMMANDS.filter((c) => c.cmd.startsWith(filter));
    if (!filteredCommands.length) {
        closeSlashMenu();
        return;
    }

    selectedIndex = 0;
    slashMenu.innerHTML = filteredCommands
        .map(
            (c, i) => `
            <div class="slash-item ${i === 0 ? 'active' : ''}" data-index="${i}">
                <span class="slash-cmd">${c.cmd}</span>
                <span class="slash-desc">${c.desc}</span>
            </div>`
        )
        .join('');

    slashMenu.classList.add('open');

    slashMenu.querySelectorAll('.slash-item').forEach((item) => {
        item.addEventListener('click', () => {
            const idx = Number(item.dataset.index);
            applyCommand(filteredCommands[idx].cmd);
        });
        item.addEventListener('mouseenter', () => {
            selectedIndex = Number(item.dataset.index);
            updateActiveItem();
        });
    });
}

function spawnGreekCoin(originEl) {
    // Prevent duplicate overlays
    if (document.querySelector('.coin-overlay')) return;

    const rect = originEl.getBoundingClientRect();
    const startX = (rect.left + rect.width / 2) - (window.innerWidth / 2);
    const startY = (rect.top + rect.height / 2) - (window.innerHeight / 2);

    const overlay = document.createElement('div');
    overlay.className = 'coin-overlay';

    const coin = document.createElement('div');
    coin.className = 'greek-coin';
    coin.style.setProperty('--start-x', `${startX}px`);
    coin.style.setProperty('--start-y', `${startY}px`);
    coin.innerHTML = `
        <div class="greek-coin-title">Cedalion</div>
        <p class="greek-coin-text">
            After the hunter Orion was blinded, he carried Cedalion on his shoulders to act as his eyes.
            Cedalion guided him east toward the sun god Helios, whose rays restored Orion's sight.
        </p>
    `;

    overlay.appendChild(coin);
    document.body.appendChild(overlay);

    // Dismiss on click (either on the coin or anywhere outside it)
    overlay.addEventListener('click', () => {
        if (overlay.classList.contains('is-closing')) return;
        overlay.classList.add('is-closing');
        overlay.addEventListener('animationend', () => overlay.remove(), { once: true });
    });
}

hammer.addEventListener('click', () => {
    if (hammer.classList.contains('is-striking')) return;

    hammer.classList.add('is-striking');
    strikeCount++;

    if (strikeCount === 5) {
        strikeCount = 0;
        // Sync launch with the hammer impact frame (~44% of 0.54s)
        setTimeout(() => spawnGreekCoin(hammer), 240);
    }
});

hammerBody.addEventListener('animationend', () => {
    hammer.classList.remove('is-striking');
});

input.addEventListener('input', () => {
    input.style.height = 'auto';
    input.style.height = `${input.scrollHeight}px`;

    const val = input.value;
    if (val.startsWith('/') && !val.includes(' ')) {
        renderSlashMenu(val);
    } else {
        closeSlashMenu();
    }
});

input.addEventListener('keydown', (e) => {
    const isMenuOpen = slashMenu.classList.contains('open');

    if (isMenuOpen) {
        if (e.key === 'ArrowDown') {
            e.preventDefault();
            selectedIndex = (selectedIndex + 1) % filteredCommands.length;
            updateActiveItem();
            return;
        }
        if (e.key === 'ArrowUp') {
            e.preventDefault();
            selectedIndex = (selectedIndex - 1 + filteredCommands.length) % filteredCommands.length;
            updateActiveItem();
            return;
        }
        if ((e.key === 'Enter' && !e.shiftKey) || e.key === 'Tab') {
            e.preventDefault();
            applyCommand(filteredCommands[selectedIndex].cmd);
            return;
        }
        if (e.key === 'Escape') {
            e.preventDefault();
            closeSlashMenu();
            return;
        }
    }

    if (e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault();
        const text = input.value.trim();
        if (!text) return;

        closeSlashMenu();
        input.value = '';
        input.style.height = 'auto';

        if (text === '/clear') {
            transcript.innerHTML = '';
            return;
        }

        appendMessage(text, 'user');
        sendToHost({ type: 'prompt', text });
    }
});

let thinkingEl = null;

function setThinking(isBusy, text) {
    if (isBusy) {
        if (!thinkingEl) {
            thinkingEl = document.createElement('div');
            thinkingEl.className = 'msg-system msg-thinking';
            thinkingEl.innerHTML = '<span class="thinking-text"></span><span class="thinking-dots" aria-hidden="true"></span>';
            transcript.appendChild(thinkingEl);
            terminalBody.scrollTop = terminalBody.scrollHeight;
        }
        setThinkingText(text ?? 'Working');
    } else if (thinkingEl) {
        thinkingEl.remove();
        thinkingEl = null;
    }
}

function setThinkingText(text) {
    if (!thinkingEl) return;
    // CSS animates its own dots.
    thinkingEl.querySelector('.thinking-text').textContent = text.replace(/(\.{3}|…)\s*$/, '');
}

const COPILOT_LABELS = {
    starting: 'Copilot starting',
    loading: 'Copilot loading',
    signingIn: 'Sign in to Copilot (/copilot)',
    ready: 'Copilot ready',
    busy: 'Copilot busy',
    unavailable: 'Copilot unavailable',
};

function setIndicator(id, state, text, title) {
    const item = document.getElementById(id);
    item.dataset.state = state;
    item.querySelector('.status-text').textContent = text;
    item.title = title ?? '';
}

function appendMarkdownReply(markdown) {
    const container = document.createElement('div');
    container.className = 'msg-system';
    container.innerHTML = window.marked ? window.marked.parse(markdown) : markdown;

    container.querySelectorAll('pre').forEach((pre) => {
        const codeEl = pre.querySelector('code');
        if (!codeEl) return;

        const langMatch = codeEl.className.match(/language-(\S+)/);
        const langLabel = langMatch ? langMatch[1] : 'text';
        const rawCode = codeEl.textContent ?? '';

        if (window.hljs) {
            window.hljs.highlightElement(codeEl);
        }

        const wrapper = document.createElement('div');
        wrapper.className = 'code-block';

        const header = document.createElement('div');
        header.className = 'code-header';
        header.innerHTML = `
            <span class="code-lang">${langLabel}</span>
            <button type="button" class="code-copy-btn">Copy</button>
        `;

        const copyBtn = header.querySelector('.code-copy-btn');
        copyBtn.addEventListener('click', async () => {
            await navigator.clipboard.writeText(rawCode);
            copyBtn.textContent = 'Copied';
            setTimeout(() => (copyBtn.textContent = 'Copy'), 1500);
        });

        pre.replaceWith(wrapper);
        wrapper.appendChild(header);
        wrapper.appendChild(pre);
    });

    transcript.appendChild(container);
    terminalBody.scrollTop = terminalBody.scrollHeight;
}

function appendEditSummary(blocks, problems) {
    const container = document.createElement('div');
    container.className = 'msg-system msg-edits';

    const lines = [];
    blocks.forEach((b) => {
        const state = b.state === 'ok' ? '  [ok]' : b.state === 'failed' ? '  [failed]' : '';
        lines.push(`${b.op.padEnd(7)} ${b.file ?? '(locate via Roslyn)'}${state}`);
        (b.details ?? []).forEach((d) => lines.push(`          ${d}`));
    });
    problems.forEach((p) => lines.push(`warning ${p}`));

    container.textContent = `Sedalyon edits detected (${blocks.length}):\n${lines.join('\n')}`;

    if (blocks.some((b) => b.state === 'failed')) {
        const retry = document.createElement('button');
        retry.type = 'button';
        retry.className = 'code-copy-btn edits-retry';
        retry.textContent = 'Retry failed with Copilot';
        retry.addEventListener('click', () => runCommand('/retry'));
        container.appendChild(document.createElement('br'));
        container.appendChild(retry);
    }

    transcript.appendChild(container);
    terminalBody.scrollTop = terminalBody.scrollHeight;
}

const fileCards = new Map();

function renderContextBar(items, budget) {
    const bar = document.getElementById('contextBar');
    bar.replaceChildren();
    bar.hidden = items.length === 0;
    if (items.length === 0) return;

    const title = document.createElement('span');
    title.className = 'context-title';
    title.textContent = 'Context';
    bar.appendChild(title);

    items.forEach((item, i) => {
        const chip = document.createElement('span');
        chip.className = 'context-chip';
        chip.title = `${item.chars.toLocaleString()} chars`;

        const label = document.createElement('span');
        label.textContent = item.label;

        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'context-remove';
        remove.textContent = '×';
        remove.title = 'Remove from the context';
        remove.addEventListener('click', () => runCommand(`/context remove ${i + 1}`));

        chip.append(label, remove);
        bar.appendChild(chip);
    });

    // Files shared by two items count twice here; the host's limit check counts them once.
    const total = items.reduce((sum, item) => sum + item.chars, 0);
    const size = document.createElement('span');
    size.className = 'context-size' + (total > budget ? ' is-over' : '');
    size.textContent = `${total.toLocaleString()} / ${budget.toLocaleString()} chars`;
    size.title = total > budget ? 'Over the limit: method bodies will be left out' : '';
    bar.appendChild(size);

    const clear = document.createElement('button');
    clear.type = 'button';
    clear.className = 'context-clear';
    clear.textContent = 'clear';
    clear.addEventListener('click', () => runCommand('/context clear'));
    bar.appendChild(clear);
}

function runCommand(text) {
    appendMessage(text, 'user');
    sendToHost({ type: 'prompt', text });
}

function updateFileCard(file, approved, applied) {
    const card = fileCards.get(file);
    if (!card) return;

    card.classList.toggle('is-approved', approved && !applied);
    card.classList.toggle('is-held', !approved && !applied);
    card.classList.toggle('is-applied', applied);

    const badge = card.querySelector('.diff-state');
    badge.textContent = applied ? 'applied' : approved ? 'approved' : 'held';

    const toggle = card.querySelector('.diff-toggle-approve');
    toggle.textContent = approved ? 'Reject' : 'Approve';
    toggle.disabled = applied;
}

function appendDiff(msg) {
    fileCards.clear();
    const container = document.createElement('div');
    container.className = 'msg-system msg-diff';

    msg.files.forEach((f) => {
        const card = document.createElement('div');
        card.className = 'diff-file';

        const header = document.createElement('div');
        header.className = 'diff-header';
        header.innerHTML = `
            <span class="diff-caret">▸</span>
            <span class="diff-path"></span>
            <span class="diff-kind">${f.isNew ? 'new' : 'modified'}</span>
            <span class="diff-counts"><span class="diff-add">+${f.added}</span> <span class="diff-del">-${f.removed}</span></span>
            <span class="diff-state"></span>
            <button type="button" class="code-copy-btn diff-toggle-approve"></button>
        `;
        header.querySelector('.diff-path').textContent = f.file;

        const notes = document.createElement('div');
        notes.className = 'diff-notes';
        const noteLines = [
            ...(f.details ?? []).map((d) => ({ text: d, cls: '' })),
            ...(f.warnings ?? []).map((w) => ({ text: `warning ${w}`, cls: 'diff-warning' })),
            ...(f.errors ?? []).map((e) => ({ text: `new error ${e}`, cls: 'diff-error' })),
        ];
        noteLines.forEach(({ text, cls }) => {
            const line = document.createElement('div');
            line.className = cls;
            line.textContent = text;
            notes.appendChild(line);
        });

        const body = document.createElement('pre');
        body.className = 'diff-body';
        body.hidden = true;
        f.diff.split('\n').forEach((line) => {
            const span = document.createElement('span');
            span.className =
                line.startsWith('@@') ? 'diff-hunk'
                : line.startsWith('+++') || line.startsWith('---') ? 'diff-meta'
                : line.startsWith('+') ? 'diff-line-add'
                : line.startsWith('-') ? 'diff-line-del'
                : '';
            span.textContent = `${line}\n`;
            body.appendChild(span);
        });

        // Click the header (not the button) to expand or collapse the diff.
        header.addEventListener('click', (e) => {
            if (e.target.closest('button')) return;
            body.hidden = !body.hidden;
            header.querySelector('.diff-caret').textContent = body.hidden ? '▸' : '▾';
        });

        header.querySelector('.diff-toggle-approve').addEventListener('click', () => {
            const approving = !card.classList.contains('is-approved');
            sendToHost({ type: 'prompt', text: `${approving ? '/approve' : '/reject'} ${f.file}` });
        });

        card.append(header, notes, body);
        container.appendChild(card);
        fileCards.set(f.file, card);
        updateFileCard(f.file, f.approved, f.applied);
    });

    if (msg.otherErrors?.length) {
        const other = document.createElement('div');
        other.className = 'diff-notes';
        other.innerHTML = '<div class="diff-error">New errors in other files:</div>';
        msg.otherErrors.forEach((e) => {
            const line = document.createElement('div');
            line.className = 'diff-error';
            line.textContent = `  ${e}`;
            other.appendChild(line);
        });
        container.appendChild(other);
    }

    const footer = document.createElement('div');
    footer.className = 'diff-footer';
    footer.innerHTML = `
        <button type="button" class="code-copy-btn diff-apply">Apply approved</button>
        <span class="diff-hint">${msg.compileChecked ? 'Compile-checked against the loaded solution.' : 'Not compile-checked.'} Click a file to see its diff.</span>
    `;
    footer.querySelector('.diff-apply').addEventListener('click', () => runCommand('/apply'));
    container.appendChild(footer);

    transcript.appendChild(container);
    terminalBody.scrollTop = terminalBody.scrollHeight;
}

onHostMessage((msg) => {
    switch (msg.type) {
        case 'busy':
            setThinking(msg.value, msg.text);
            break;

        case 'progress':
            setThinkingText(msg.text);
            break;

        case 'copilot':
            setIndicator('copilotStatus', msg.state, COPILOT_LABELS[msg.state] ?? msg.state, msg.detail);
            break;

        case 'context':
            renderContextBar(msg.items ?? [], msg.budget);
            break;

        case 'model':
            setIndicator('modelStatus', msg.model ? 'model' : 'none',
                msg.model ? `Model: ${msg.model}` : 'Model unknown',
                '/model to list or switch Copilot models');
            break;

        case 'solution': {
            const solutionText =
                msg.state === 'ready' ? msg.text
                : msg.state === 'loading' ? `Loading ${msg.text}`
                : msg.state === 'error' ? msg.text
                : 'No solution';
            setIndicator('solutionStatus', msg.state, solutionText);
            break;
        }

        case 'reply':
            appendMarkdownReply(msg.markdown ?? msg.text ?? '');
            // Work may still be running (the host always ends it with busy=false): keep its line last.
            if (thinkingEl) {
                transcript.appendChild(thinkingEl);
                terminalBody.scrollTop = terminalBody.scrollHeight;
            }
            break;

        case 'edits':
            appendEditSummary(msg.blocks ?? [], msg.problems ?? []);
            break;

        case 'diff':
            appendDiff(msg);
            break;

        case 'filestate':
            updateFileCard(msg.file, msg.approved, msg.applied);
            break;

        case 'status':
            statusLeft.textContent = msg.text;
            break;
    }
});

// Tell the host the listener above is up; it then reopens the saved solution.
sendToHost({ type: 'ready' });
