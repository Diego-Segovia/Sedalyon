import { sendToHost, onHostMessage } from './bridge.js';

const COMMANDS = [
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

let filteredCommands = [];
let selectedIndex = 0;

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

onHostMessage((msg) => {
    switch (msg.type) {
        case 'busy':
            setThinking(msg.value);
            break;

        case 'reply':
            setThinking(false);
            appendMarkdownReply(msg.markdown ?? msg.text ?? '');
            break;

        case 'status':
            statusLeft.textContent = msg.text;
            break;
    }
});