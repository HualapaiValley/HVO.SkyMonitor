// Kept on the page element, because a retried import can load this module twice.
const watchKey = Symbol.for('hvo.outsideClicks');

// Reports a click outside the open download menu. Clicks with every menu closed stay in the browser, and a reported
// click still reaches its own target, so links and buttons keep working.
export function watchOutsideClicks(page, receiver) {
    if (!page?.isConnected) return;
    // An earlier call can have run without its acknowledgement reaching the server. Only the newest receiver stays.
    unwatchOutsideClicks(page);
    const click = event => {
        const menu = page.querySelector('.download-menu--open');
        if (menu && !menu.contains(event.target)) {
            receiver.invokeMethodAsync('DismissDownloadMenu', menu.dataset.artifactId).catch(() => {});
        }
    };
    // The page can leave the document before .NET disposal reaches JS. Release the document listener locally.
    const observer = new MutationObserver(() => { if (!page.isConnected) unwatchOutsideClicks(page); });
    observer.observe(document.body, { childList: true, subtree: true });
    // Capture on the document, so a handler that stops propagation cannot hide the click.
    document.addEventListener('click', click, true);
    page[watchKey] = { click, observer };
}

export function unwatchOutsideClicks(page) {
    const watch = page?.[watchKey];
    if (!watch) return;
    watch.observer.disconnect();
    document.removeEventListener('click', watch.click, true);
    delete page[watchKey];
}
