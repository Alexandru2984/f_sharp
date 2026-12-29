// Signing in, creating an account and recovering one.
import { $, attempt, fill, formProblem, handleForm, html, openDialog, post, saveFile } from './core.js';
import { enterApp, languageSwitch } from './shared.js';
import { t } from './i18n.js';
import { passkeysWork, usePasskey } from './passkeys.js';

const password = (id, label, autocomplete, hint) => html`<div class="field"><label for="${id}">${label}</label>
    <div class="reveal"><input id="${id}" name="password" type="password" required maxlength="72" ${autocomplete === 'new-password' && html`minlength="12"`} autocomplete="${autocomplete}" ${hint && html`aria-describedby="${id}-hint"`}>
    <button type="button" data-reveal aria-pressed="false">Show</button></div>${hint && html`<small id="${id}-hint">${hint}</small>`}</div>`;

const username = html`<div class="field"><label for="username">Username</label><input id="username" name="username" required maxlength="50" autocomplete="username" autocapitalize="none" spellcheck="false"></div>`;

export function wireReveal(root) {
    root.addEventListener('click', event => {
        const button = event.target.closest('[data-reveal]');
        if (!button) return;
        const input = button.previousElementSibling, show = input.type === 'password';
        input.type = show ? 'text' : 'password';
        button.textContent = show ? t`Hide` : t`Show`;
        button.setAttribute('aria-pressed', String(show));
    });
}

/** Recovery codes are shown once; the dialog closes only on purpose. */
export function showRecoveryCodes(codes, done = () => {}) {
    const text = `${t`Finance Anomaly Detector recovery codes`}\n${location.host}, ${new Date().toISOString().slice(0, 10)}\n${t`Each code works once.`}\n\n${codes.join('\n')}\n`;
    const dialog = openDialog(t`Save your recovery codes`, html`<p>If you forget your password, one of these codes lets you set a new one. There is no email reset, so keep them somewhere safe. Each code works once, and they are shown only now.</p>
        <ol class="codes">${codes.map(code => html`<li><code>${code}</code></li>`)}</ol>
        <div class="actions"><button type="button" class="button" data-save>Download</button><button type="button" class="button plain" data-copy>Copy</button></div>
        <label class="check"><input type="checkbox" id="codes-saved"> I have saved these codes</label>
        <div class="actions"><button type="button" class="button" data-done disabled>Continue</button></div>`);
    let saved = false;
    $('.dialog-head [data-close]', dialog).remove();
    dialog.addEventListener('cancel', event => { if (!saved) event.preventDefault(); });
    dialog.addEventListener('click', event => { if (event.target === dialog && !saved) event.stopImmediatePropagation(); }, true);
    $('[data-save]', dialog).addEventListener('click', () => saveFile('finance-recovery-codes.txt', 'text/plain', text));
    $('[data-copy]', dialog).addEventListener('click', event => attempt(event.currentTarget, async () => {
        await navigator.clipboard.writeText(text);
        $('[data-copy]', dialog).textContent = t`Copied`;
    }));
    $('#codes-saved', dialog).addEventListener('change', event => { saved = event.target.checked; $('[data-done]', dialog).disabled = !saved; });
    $('[data-done]', dialog).addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', done);
}

const codeField = html`<div class="field"><label for="code">Code from your authenticator app</label>
    <input id="code" name="code" required maxlength="24" autocomplete="one-time-code" autocapitalize="characters" spellcheck="false">
    <small>Lost your phone? Enter one of your recovery codes instead.</small></div>`;

const demoOffer = html`<p class="aside">Just looking? <button type="button" class="text-button" data-demo>Open the demo</button> with sample data. No account needed.</p>`;

function wireDemo(root) {
    $('[data-demo]', root)?.addEventListener('click', event => attempt(event.currentTarget, startDemo));
}

export async function startDemo() {
    await post('guest', { timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone });
    await enterApp();
}

export const login = {
    view: () => html`<section class="access"><h1 tabindex="-1">Sign in</h1>
        <form>${username}${password('password', t`Password`, 'current-password')}<div id="second-step"></div>
            <label class="check"><input type="checkbox" name="remember"> Keep me signed in on this device</label>
            ${formProblem}<div class="actions"><button type="submit" class="button">Sign in</button><a href="#recover">Forgot your password?</a></div>
            ${passkeysWork() && html`<div class="actions"><button type="button" class="button plain" data-passkey>Sign in with a passkey</button></div>`}</form>
        <p class="aside">New here? <a href="#register">Create an account</a></p>${demoOffer}${languageSwitch}</section>`,
    ready(root) {
        wireReveal(root);
        wireDemo(root);
        handleForm($('form', root), async values => {
            try {
                await post('login', { username: values.username, password: values.password, code: values.code ?? '', remember: values.remember === 'on' });
            } catch (error) {
                if (error.code !== 'second-factor-required') throw error;
                fill($('#second-step', root), codeField);
                $('#code', root).focus();
                return;
            }
            await enterApp();
        });
        $('[data-passkey]', root)?.addEventListener('click', event => attempt(event.currentTarget, async () => {
            $('.form-problem', root).textContent = '';
            await post('passkey/login', { passkey: await usePasskey(await post('passkey/start')), remember: $('[name="remember"]', root).checked });
            await enterApp();
        }, message => { $('.form-problem', root).textContent = message; }));
    }
};

export const register = {
    view: () => html`<section class="access"><h1 tabindex="-1">Create an account</h1>
        <form>${username}${password('password', t`Password`, 'new-password', t`At least 12 characters. A few unrelated words work well.`)}
            ${formProblem}<div class="actions"><button type="submit" class="button">Create account</button></div></form>
        <p class="aside">No email needed. Read what is stored in the <a href="/privacy">privacy notes</a>.</p>
        <p class="aside">Already registered? <a href="#login">Sign in</a></p>${demoOffer}${languageSwitch}</section>`,
    ready(root) {
        wireReveal(root);
        wireDemo(root);
        handleForm($('form', root), async values => {
            const { recoveryCodes } = await post('register', { username: values.username, password: values.password });
            await enterApp();
            showRecoveryCodes(recoveryCodes);
        });
    }
};

export const recover = {
    view: () => html`<section class="access"><h1 tabindex="-1">Set a new password</h1>
        <p>You need one of the recovery codes you saved when you created the account.</p>
        <form>${username}
            <div class="field"><label for="recovery-code">Recovery code</label><input id="recovery-code" name="recoveryCode" required maxlength="40" autocomplete="off" autocapitalize="characters" spellcheck="false" placeholder="XXXX-XXXX-XXXX-XXXX"></div>
            ${password('password', t`New password`, 'new-password', t`At least 12 characters.`)}<div id="second-step"></div>
            ${formProblem}<div class="actions"><button type="submit" class="button">Set password and sign in</button><a href="#login">Back to sign in</a></div></form>${languageSwitch}</section>`,
    ready(root) {
        wireReveal(root);
        handleForm($('form', root), async values => {
            try {
                await post('recover', { username: values.username, recoveryCode: values.recoveryCode, newPassword: values.password, code: values.code ?? '' });
            } catch (error) {
                if (error.code !== 'second-factor-required') throw error;
                fill($('#second-step', root), html`<div class="field"><label for="code">Code from your authenticator app</label><input id="code" name="code" required maxlength="10" inputmode="numeric" autocomplete="one-time-code"></div>`);
                $('#code', root).focus();
                return;
            }
            await enterApp();
        });
    }
};
