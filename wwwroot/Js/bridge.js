export function sendToHost(payload) {
    if (window.chrome?.webview) {
        window.chrome.webview.postMessage(payload);
    } else {
        console.warn('WebView2 host not available:', payload);
    }
}

export function onHostMessage(handler) {
    if (window.chrome?.webview) {
        window.chrome.webview.addEventListener('message', (event) => {
            handler(event.data);
        });
    }
}