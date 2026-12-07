const form = document.getElementById('search-form');
const tripMode = document.getElementById('trip-mode');
const modeFilters = document.querySelectorAll('[data-trip-mode]');
const searchButton = form.querySelector('button');
const searchButtonLabel = searchButton.innerHTML;
const searchStatus = form.querySelector('.search-status');
const searchOverlay = document.getElementById('search-overlay');
let searchInProgress = false;

function updateTripMode() {
    modeFilters.forEach((section) => {
        const active = section.dataset.tripMode === tripMode.value;
        section.hidden = !active;
        section.querySelectorAll('input').forEach((input) => { input.disabled = !active; });
    });
}

tripMode.addEventListener('change', updateTripMode);
updateTripMode();

form.addEventListener('submit', (event) => {
    if (searchInProgress) {
        event.preventDefault();
        return;
    }
    searchOverlay.showModal();
    searchInProgress = true;
    searchButton.disabled = true;
    searchButton.textContent = 'Searching...';
    searchStatus.hidden = false;
});

searchOverlay.addEventListener('cancel', (event) => event.preventDefault());
searchOverlay.addEventListener('keydown', (event) => {
    if (event.key === 'Tab') event.preventDefault();
});
window.addEventListener('pageshow', (event) => {
    if (!event.persisted || !searchInProgress) return;
    searchOverlay.close();
    searchInProgress = false;
    searchButton.disabled = false;
    searchButton.innerHTML = searchButtonLabel;
    searchStatus.hidden = true;
});

const compareKey = 'flightwatch.compare.v1';
const compareFields = ['kind', 'route', 'dates', 'details', 'status', 'price', 'link'];
const compareWidget = document.getElementById('compare-widget');
const comparePanel = document.getElementById('compare-panel');
const compareToggle = document.getElementById('compare-toggle');
const compareCount = document.getElementById('compare-count');
const compareList = document.getElementById('compare-list');
const compareEmpty = document.getElementById('compare-empty');
const compareError = document.getElementById('compare-error');
const saveButtons = document.querySelectorAll('[data-save-flight]');
const priceFormat = new Intl.NumberFormat('en-PH', { maximumFractionDigits: 2 });

function isSafeSearchLink(link) {
    if (!link) return true;
    try {
        const url = new URL(link);
        return url.protocol === 'https:' && url.hostname === 'www.aviasales.com' &&
            !url.username && !url.password;
    } catch (error) {
        if (error instanceof TypeError) return false;
        throw error;
    }
}

function validFlight(flight) {
    return flight && compareFields.every((field) => typeof flight[field] === 'string') &&
        flight.kind && flight.route && flight.dates && flight.status && flight.price.trim() &&
        Number.isFinite(Number(flight.price)) && Number(flight.price) >= 0 &&
        isSafeSearchLink(flight.link) && typeof flight.savedAt === 'string' &&
        !Number.isNaN(Date.parse(flight.savedAt));
}

function flightKey(flight) {
    return JSON.stringify(compareFields.map((field) => flight[field]));
}

function readFlights() {
    const stored = localStorage.getItem(compareKey);
    if (stored === null) return [];
    const flights = JSON.parse(stored);
    if (!Array.isArray(flights) || !flights.every(validFlight)) {
        throw new Error('Invalid saved flight data.');
    }
    return flights;
}

function showCompareError(message) {
    compareError.textContent = message;
    compareError.hidden = false;
    setCompareOpen(true);
    saveButtons.forEach((button) => { button.disabled = true; });
}

function setCompareOpen(open) {
    comparePanel.hidden = !open;
    compareToggle.setAttribute('aria-expanded', String(open));
}

compareToggle.addEventListener('click', () => setCompareOpen(comparePanel.hidden));
document.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape' || comparePanel.hidden || searchOverlay.open) return;
    const focusWasInside = comparePanel.contains(document.activeElement);
    setCompareOpen(false);
    if (focusWasInside) compareToggle.focus();
});

function addText(parent, tag, text, className) {
    const element = document.createElement(tag);
    if (className) element.className = className;
    element.textContent = text;
    parent.append(element);
}

function renderFlights(flights) {
    compareError.hidden = true;
    compareCount.textContent = `(${flights.length})`;
    compareEmpty.hidden = flights.length > 0;
    compareList.replaceChildren();
    flights.forEach((flight) => {
        const card = document.createElement('article');
        card.className = 'compare-item';
        addText(card, 'h3', flight.route);
        addText(card, 'p', `${flight.kind} · ${flight.dates}`, 'muted');
        const price = document.createElement('p');
        price.className = 'price';
        price.textContent = `PHP ${priceFormat.format(Number(flight.price))}`;
        addText(price, 'small', 'per person');
        card.append(price);
        addText(card, 'p', flight.status, 'muted');
        if (flight.details) addText(card, 'p', flight.details, 'segment');
        addText(card, 'p', `Saved ${new Date(flight.savedAt).toLocaleString()}`, 'muted');
        if (flight.link) {
            const link = document.createElement('a');
            link.href = flight.link;
            link.target = '_blank';
            link.rel = 'noopener noreferrer';
            link.textContent = 'Open cached search';
            card.append(link);
        }
        const actions = document.createElement('div');
        actions.className = 'card-foot';
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'compare-action';
        remove.textContent = 'Remove';
        remove.setAttribute('aria-label', `Remove ${flight.route} from comparison`);
        remove.addEventListener('click', () => {
            try {
                const updated = readFlights().filter((item) => flightKey(item) !== flightKey(flight));
                localStorage.setItem(compareKey, JSON.stringify(updated));
                renderFlights(updated);
            } catch {
                showCompareError('Could not remove the flight. Check your browser storage and try again.');
            }
        });
        actions.append(remove);
        card.append(actions);
        compareList.append(card);
    });
    const keys = new Set(flights.map(flightKey));
    saveButtons.forEach((button) => {
        const saved = keys.has(flightKey(button.dataset));
        button.hidden = false;
        button.disabled = saved;
        button.textContent = saved ? 'Saved for comparison' : 'Save to compare';
    });
}

compareWidget.hidden = false;
try {
    renderFlights(readFlights());
} catch {
    compareEmpty.hidden = true;
    showCompareError('Saved flights could not be read. Check your browser storage; existing data was not changed.');
}

saveButtons.forEach((button) => {
    button.addEventListener('click', () => {
        try {
            const flight = Object.fromEntries(compareFields.map((field) => [field, button.dataset[field]]));
            flight.savedAt = new Date().toISOString();
            if (!validFlight(flight)) throw new Error('Invalid flight details.');
            const flights = readFlights();
            if (!flights.some((item) => flightKey(item) === flightKey(flight))) flights.push(flight);
            localStorage.setItem(compareKey, JSON.stringify(flights));
            renderFlights(flights);
            setCompareOpen(true);
        } catch {
            showCompareError('Could not save the flight. Check the flight details and browser storage, then reload the page.');
        }
    });
});

window.addEventListener('storage', (event) => {
    if (event.key !== compareKey && event.key !== null) return;
    try {
        renderFlights(readFlights());
    } catch {
        showCompareError('Saved flights could not be read. Check your browser storage; existing data was not changed.');
    }
});
