// Small SVG charts. Each one is drawn at its real width, answers to pointer and
// keyboard, and has its numbers in a table next to it.
import { $, amount, fill, html, isoDate, longDate, moneyText, roughly, rounded, shortMonth } from './core.js';
import { capital, plural, t } from './i18n.js';

const tick = value => value >= 1e6 ? `${roughly(value / 1e6)}M` : value >= 1e4 ? `${roughly(value / 1e3)}k` : rounded(value);

/** A round axis maximum with two to five steps. */
function scale(max) {
    if (max <= 0) return { top: 1, steps: [0] };
    const raw = max / 4;
    const power = 10 ** Math.floor(Math.log10(raw));
    const step = [1, 2, 2.5, 5, 10].map(m => m * power).find(s => s >= raw);
    const top = Math.ceil(max / step) * step;
    return { top, steps: Array.from({ length: Math.round(top / step) + 1 }, (_, i) => i * step) };
}

/** Redraws on width changes; the observer ends with the element. */
function responsive(host, draw) {
    let width = 0;
    const observer = new ResizeObserver(() => {
        if (!host.isConnected) return observer.disconnect();
        const next = Math.floor(host.clientWidth);
        if (next > 0 && next !== width) { width = next; draw(width); }
    });
    observer.observe(host);
}

/**
 * Pointer and arrow keys select a column; `show(index)` returns the text and
 * where the tip points to.
 */
function inspect(host, count, indexAt, show) {
    const tip = $('.tip', host);
    const svg = $('svg', host);
    const cursor = $('.cursor', host);
    let current = -1;
    const select = index => {
        current = index;
        if (index < 0) { tip.hidden = true; cursor?.setAttribute('visibility', 'hidden'); return; }
        const { x, y, markup } = show(index);
        fill(tip, markup);
        tip.hidden = false;
        const half = tip.offsetWidth / 2;
        tip.style.left = `${Math.min(Math.max(x, half), host.clientWidth - half)}px`;
        tip.style.top = `${Math.max(0, y - tip.offsetHeight - 12)}px`;
        if (cursor) { cursor.setAttribute('x1', x); cursor.setAttribute('x2', x); cursor.setAttribute('visibility', 'visible'); }
    };
    svg.addEventListener('pointermove', event => {
        const box = svg.getBoundingClientRect();
        select(indexAt(event.clientX - box.left, event.clientY - box.top));
    });
    svg.addEventListener('pointerleave', () => select(-1));
    svg.addEventListener('blur', () => select(-1));
    svg.addEventListener('keydown', event => {
        const move = { ArrowRight: 1, ArrowLeft: -1, Home: -count, End: count }[event.key];
        if (!move) return;
        event.preventDefault();
        select(Math.min(count - 1, Math.max(0, current + move)));
    });
}

const frame = (width, height, label, body) => html`<svg width="${width}" height="${height}" viewBox="0 0 ${width} ${height}"
    role="img" tabindex="0" aria-label="${label}">${body}</svg><div class="tip" hidden></div>`;

const grid = (steps, y, left, right) => steps.map(step => html`<line class="${step === 0 ? 'axis' : 'grid'}" x1="${left}" x2="${right}" y1="${y(step)}" y2="${y(step)}"></line>
    <text class="tick" x="${left - 8}" y="${y(step) + 4}" text-anchor="end">${tick(step)}</text>`);

export const tableView = (head, rows) => html`<details class="table-view"><summary>Show the numbers</summary><div class="scroll" tabindex="0" role="region" aria-label="The numbers as a table"><table>
    <thead><tr>${head.map(h => html`<th scope="col">${h}</th>`)}</tr></thead>
    <tbody>${rows.map(row => html`<tr>${row.map((cell, i) => i === 0 ? html`<th scope="row">${cell}</th>` : html`<td>${cell}</td>`)}</tr>`)}</tbody></table></div></details>`;

/** Running total of this month against the last one, with the expected finish. */
export function monthChart(host, { daily, previous, day, days, projected, currency, names }) {
    responsive(host, width => {
        const height = Math.round(Math.min(320, Math.max(210, width * .42)));
        const left = 44, right = width - 14, top = 26, bottom = height - 26;
        const totals = daily.map(d => d.cumulative);
        const spent = totals.at(-1) ?? 0;
        const { top: max, steps } = scale(Math.max(projected, spent, previous.at(-1) ?? 0));
        const span = Math.max(days, previous.length) - 1;
        const x = index => left + (right - left) * index / span;
        const y = value => bottom - (bottom - top) * value / max;
        const path = values => values.map((v, i) => `${i ? 'L' : 'M'}${x(i).toFixed(1)} ${y(v).toFixed(1)}`).join('');
        const shown = [0, 7, 14, 21, days - 1];
        fill(host, frame(width, height, t`Spending through day ${day}: ${moneyText(spent, currency)}. Expected by the end of the month: ${moneyText(projected, currency)}.`, html`
            ${grid(steps, y, left, right)}
            ${shown.map(i => html`<text class="tick" x="${x(i)}" y="${height - 6}" text-anchor="${i === days - 1 ? 'end' : 'middle'}">${i + 1}</text>`)}
            <line class="cursor" y1="${top}" y2="${bottom}" visibility="hidden"></line>
            <path class="line before" d="${path(previous)}"></path>
            ${day < days && html`<path class="line expected" d="M${x(day - 1)} ${y(spent)}L${x(days - 1)} ${y(projected)}"></path>
                <circle class="dot open" cx="${x(days - 1)}" cy="${y(projected)}" r="4"></circle>`}
            <path class="line now" d="${path(totals)}"></path>
            <circle class="dot now" cx="${x(day - 1)}" cy="${y(spent)}" r="5"></circle>`));
        inspect(host, span + 1, px => Math.min(span, Math.max(0, Math.round((px - left) / (right - left) * span))), i => {
            const now = totals[i], before = previous[i];
            const ahead = i >= day && i < days ? spent + (projected - spent) * (i - day + 1) / (days - day) : undefined;
            return { x: x(i), y: y(Math.max(now ?? 0, before ?? 0, ahead ?? 0)), markup: html`<strong>Day ${i + 1}</strong>
                ${now !== undefined && html`<span><i class="key now"></i>${names[0]} ${amount(now)}</span>`}
                ${ahead !== undefined && html`<span><i class="key expected"></i>Expected ${amount(ahead)}</span>`}
                ${before !== undefined && html`<span><i class="key before"></i>${names[1]} ${amount(before)}</span>`}` };
        });
    });
}

/** Rounded at the data end, square on the baseline. */
const column = (x, y, width, height, up = true) => {
    const r = Math.min(4, width / 2, Math.abs(height));
    if (height <= 0) return '';
    return up
        ? `M${x} ${y + height}V${y + r}Q${x} ${y} ${x + r} ${y}H${x + width - r}Q${x + width} ${y} ${x + width} ${y + r}V${y + height}Z`
        : `M${x} ${y}V${y + height - r}Q${x} ${y + height} ${x + r} ${y + height}H${x + width - r}Q${x + width} ${y + height} ${x + width} ${y + height - r}V${y}Z`;
};

/** One bar per item, optionally with a thin mark for the value to compare with. */
export function barChart(host, { items, currency, label, compare, onSelect }) {
    responsive(host, width => {
        const height = 220, left = 44, right = width - 4, top = 14, bottom = height - 26;
        const { top: max, steps } = scale(Math.max(...items.map(i => Math.max(i.value, i.before ?? 0))));
        const slot = (right - left) / items.length;
        const bar = Math.max(3, Math.min(34, slot - (slot > 14 ? 8 : 2)));
        const x = index => left + slot * index + (slot - bar) / 2;
        const y = value => bottom - (bottom - top) * value / max;
        const every = Math.ceil(items.length / Math.max(1, Math.floor((right - left) / 34)));
        fill(host, frame(width, height, label, html`${grid(steps, y, left, right)}
            ${items.map((item, i) => html`<path class="bar" d="${column(x(i), y(item.value), bar, bottom - y(item.value))}"></path>
                ${item.before > 0 && html`<line class="reference" x1="${x(i) - 3}" x2="${x(i) + bar + 3}" y1="${y(item.before)}" y2="${y(item.before)}"></line>`}
                ${i % every === 0 && html`<text class="tick" x="${x(i) + bar / 2}" y="${height - 6}" text-anchor="middle">${item.label}</text>`}`)}`));
        const indexAt = px => px < left ? -1 : Math.min(items.length - 1, Math.floor((px - left) / slot));
        inspect(host, items.length, indexAt, i => ({ x: x(i) + bar / 2, y: y(Math.max(items[i].value, items[i].before ?? 0)),
            markup: html`<strong>${items[i].name ?? items[i].label}</strong><span>${moneyText(items[i].value, currency)}</span>
                ${compare && html`<span><i class="key reference"></i>${compare} ${amount(items[i].before ?? 0)}</span>`}` }));
        if (onSelect) {
            $('svg', host).classList.add('selectable');
            $('svg', host).addEventListener('click', event => {
                const i = indexAt(event.clientX - host.getBoundingClientRect().left);
                if (i >= 0) onSelect(items[i]);
            });
        }
    });
}

/** Money in above the line, money out below it. */
export function flowChart(host, { months, currency }) {
    responsive(host, width => {
        const height = 280, left = 44, right = width - 4, top = 14, bottom = height - 26;
        const { top: max, steps } = scale(Math.max(1, ...months.flatMap(m => [m.income, m.spent])));
        const zero = (top + bottom) / 2, unit = (bottom - top) / 2 / max;
        const slot = (right - left) / months.length;
        const bar = Math.max(6, Math.min(34, slot - 8));
        const x = index => left + slot * index + (slot - bar) / 2;
        const y = value => zero - value * unit;
        const every = Math.ceil(40 / slot);
        fill(host, frame(width, height, t`Income and spending per month`, html`
            ${steps.filter(s => s > 0).map(s => [s, -s].map(v => html`<line class="grid" x1="${left}" x2="${right}" y1="${y(v)}" y2="${y(v)}"></line>
                <text class="tick" x="${left - 8}" y="${y(v) + 4}" text-anchor="end">${tick(s)}</text>`))}
            ${months.map((m, i) => html`<path class="bar income" d="${column(x(i), y(m.income), bar, zero - y(m.income) - 1)}"></path>
                <path class="bar" d="${column(x(i), zero + 1, bar, m.spent * unit - 1, false)}"></path>
                ${i % every === 0 && html`<text class="tick" x="${x(i) + bar / 2}" y="${height - 6}" text-anchor="middle">${shortMonth(m.month)}</text>`}`)}
            <line class="axis" x1="${left}" x2="${right}" y1="${zero}" y2="${zero}"></line>`));
        inspect(host, months.length, px => px < left ? -1 : Math.min(months.length - 1, Math.floor((px - left) / slot)), i => ({ x: x(i) + bar / 2, y: y(months[i].income),
            markup: html`<strong>${shortMonth(months[i].month)} ${months[i].month.slice(0, 4)}</strong>
                <span><i class="key income"></i>In ${amount(months[i].income)}</span><span><i class="key now"></i>Out ${amount(months[i].spent)}</span>
                <span>Left ${moneyText(months[i].net, currency)}</span>` }));
    });
}

/** Twelve small month calendars; darker days cost more. */
export function yearCalendar(host, { year, days, currency, first, last, onSelect }) {
    const totals = new Map(days.map(d => [d.date, d]));
    // Steps by rank, so that one rent payment does not wash out every other day.
    const sorted = days.map(d => d.total).sort((a, b) => a - b);
    const limits = [.2, .4, .6, .8].map(q => sorted[Math.floor(sorted.length * q)] ?? 0);
    const level = total => 1 + limits.filter(limit => total > limit).length;
    fill(host, html`<div class="months">${Array.from({ length: 12 }, (_, m) => {
        const start = new Date(year, m, 1);
        const lead = (start.getDay() + 6) % 7;
        const length = new Date(year, m + 1, 0).getDate();
        return html`<div class="month"><h3>${capital(shortMonth(isoDate(start)))}</h3><div class="days">
            ${Array.from({ length }, (_, d) => {
                const date = isoDate(new Date(year, m, d + 1));
                const day = totals.get(date);
                const start = d === 0 ? `from-${lead + 1}` : '';
                return day
                    ? html`<button type="button" class="day level-${level(day.total)} ${start}" data-day="${date}" aria-label="${longDate(date)}: ${moneyText(day.total, currency)}, ${plural(day.count, 'charge')}"></button>`
                    : html`<span class="day ${date < first || date > last ? 'outside' : ''} ${start}"></span>`;
            })}</div></div>`;
    })}</div>
    <p class="scale"><span>Less</span>${[1, 2, 3, 4, 5].map(n => html`<i class="day level-${n}"></i>`)}<span>More, in ${currency}</span></p><div class="tip" hidden></div>`);
    const tip = $('.tip', host);
    const show = event => {
        const button = event.target.closest('[data-day]');
        tip.hidden = !button;
        if (!button) return;
        const day = totals.get(button.dataset.day);
        fill(tip, html`<strong>${capital(longDate(day.date))}</strong><span>${moneyText(day.total, currency)}</span><span>${plural(day.count, 'charge')}</span>`);
        const box = host.getBoundingClientRect(), at = button.getBoundingClientRect(), half = tip.offsetWidth / 2;
        tip.style.left = `${Math.min(Math.max(at.left - box.left + at.width / 2, half), host.clientWidth - half)}px`;
        tip.style.top = `${at.top - box.top - tip.offsetHeight - 8}px`;
    };
    host.addEventListener('pointerover', show);
    host.addEventListener('focusin', show);
    host.addEventListener('pointerleave', () => { tip.hidden = true; });
    host.addEventListener('click', event => {
        const button = event.target.closest('[data-day]');
        if (button) onSelect(button.dataset.day);
    });
}

/** A thin filled track; the numbers always stand next to it. */
export const meter = (share, { over = false, expected } = {}) => html`<svg class="meter ${over ? 'over' : ''}" width="100%" height="8" aria-hidden="true">
    <rect class="track" width="100%" height="8" rx="4"></rect>
    <rect class="fill" width="${Math.min(100, Math.max(share > 0 ? 1 : 0, share))}%" height="8" rx="4"></rect>
    ${expected > share && expected <= 100 && html`<rect class="expected-mark" x="${expected}%" width="2" height="8"></rect>`}</svg>`;

/** This charge against the usual one, on one scale. */
export const comparison = (typical, value, currency) => html`<svg class="comparison" width="100%" height="34" role="img" aria-label="Usually ${moneyText(typical, currency)}, this time ${moneyText(value, currency)}">
    <rect class="usual" y="0" width="${Math.max(1, typical / Math.max(typical, value) * 100)}%" height="13" rx="2"></rect>
    <rect class="this" y="19" width="${Math.max(1, value / Math.max(typical, value) * 100)}%" height="13" rx="2"></rect></svg>`;
