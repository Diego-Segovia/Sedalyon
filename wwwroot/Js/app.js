import { sendToHost, onHostMessage } from './bridge.js';

const COMMANDS = [
    { cmd: '/copilot', desc: 'Open the embedded M365 Copilot browser window' },
    { cmd: '/contract', desc: 'Teach Copilot the Sedalyon code-block contract (add "show" to print it)' },
    { cmd: '/raw', desc: 'Show the last Copilot reply as raw markdown, unrendered' },
    { cmd: '/sln', desc: 'Load a local .sln into Roslyn MSBuildWorkspace' },
    { cmd: '/context', desc: 'Attach C# files or symbols to the next Copilot prompt' },
    { cmd: '/diff', desc: 'Preview pending Roslyn syntax tree changes' },
    { cmd: '/apply', desc: 'Write approved changes to disk' },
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

function setThinking(isBusy) {
    if (isBusy) {
        if (!thinkingEl) {
            thinkingEl = document.createElement('div');
            thinkingEl.className = 'msg-system msg-thinking';
            thinkingEl.textContent = 'Waiting for Copilot...';
            transcript.appendChild(thinkingEl);
            terminalBody.scrollTop = terminalBody.scrollHeight;
        }
    } else if (thinkingEl) {
        thinkingEl.remove();
        thinkingEl = null;
    }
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

    const lines = blocks.map((b) => `${b.op.padEnd(7)} ${b.file ?? '(locate via Roslyn)'}`);
    problems.forEach((p) => lines.push(`warning ${p}`));

    container.textContent = `Sedalyon edits detected (${blocks.length}):\n${lines.join('\n')}`;
    transcript.appendChild(container);
    terminalBody.scrollTop = terminalBody.scrollHeight;
}

onHostMessage((msg) => {
    switch (msg.type) {
        case 'busy':
            setThinking(msg.value);
            break;

        case 'reply':
            setThinking(false);
            appendMarkdownReply(msg.markdown ?? msg.text ?? '');
            break;

        case 'edits':
            appendEditSummary(msg.blocks ?? [], msg.problems ?? []);
            break;

        case 'status':
            statusLeft.textContent = msg.text;
            break;
    }
});