// Runs before the first paint so that a chosen theme or language never flashes.
{
    const root = document.documentElement;
    let saved = {};
    try { saved = { theme: localStorage.getItem('theme'), language: localStorage.getItem('language') }; } catch { /* Storage can be blocked; the system's choices apply. */ }
    const remember = language => { try { localStorage.setItem('language', language); } catch { /* applies to this page only */ } };

    if (saved.theme === 'light' || saved.theme === 'dark') root.dataset.theme = saved.theme;
    // Public pages exist once per language; the application is one page for all of them.
    if (root.dataset.languages) {
        const offered = root.dataset.languages.split(' ');
        root.lang = [saved.language, ...navigator.languages.map(code => code.slice(0, 2))].find(code => offered.includes(code)) ?? 'en';
    } else if (root.lang === 'ro' && !saved.language) remember('ro');
    document.addEventListener('click', event => {
        const link = event.target.closest('a[data-language]');
        if (link) remember(link.dataset.language);
    });
}
