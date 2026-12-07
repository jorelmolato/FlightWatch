const form = document.getElementById('search-form');
const tripMode = document.getElementById('trip-mode');
const modeFilters = document.querySelectorAll('[data-trip-mode]');

function updateTripMode() {
    modeFilters.forEach((section) => {
        const active = section.dataset.tripMode === tripMode.value;
        section.hidden = !active;
        section.querySelectorAll('input').forEach((input) => { input.disabled = !active; });
    });
}

tripMode.addEventListener('change', updateTripMode);
updateTripMode();

form.addEventListener('submit', () => {
    const button = form.querySelector('button');
    button.disabled = true;
    button.textContent = 'Searching...';
    form.querySelector('.search-status').hidden = false;
});
