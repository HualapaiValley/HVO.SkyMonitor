export function reportFailedPreviews(grid) {
    if (!grid?.isConnected) return;
    for (const image of grid.querySelectorAll('.capture-image img')) {
        if (image.complete && image.naturalWidth === 0) {
            image.dispatchEvent(new Event('error'));
        }
    }
}
