// Reports a click outside the open download menu. Clicks with every menu closed stay in the browser, and a reported
// click still reaches its own target, so links and buttons keep working.
export function watchOutsideClicks(page, receiver) {
    if (!page) return;
    const click = event => {
        // The page can leave the document before .NET disposal reaches JS.
        if (!page.isConnected) {
            document.removeEventListener('click', click, true);
            return;
        }
        const menu = page.querySelector('.download-menu--open');
        if (menu && !menu.contains(event.target)) {
            receiver.invokeMethodAsync('DismissDownloadMenu', menu.dataset.artifactId).catch(() => {});
        }
    };
    // Capture on the document, so a handler that stops propagation cannot hide the click.
    document.addEventListener('click', click, true);
}
