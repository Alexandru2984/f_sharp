// The browser's part of passkeys (WebAuthn).
import { ApiError } from './core.js';
import { t } from './i18n.js';

export const passkeysWork = () => 'PublicKeyCredential' in window;

// Written out because older browsers cannot convert the options and answers themselves.
const toBytes = text => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));
const toText = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '');
const known = list => (list ?? []).map(key => ({ ...key, id: toBytes(key.id) }));

async function ask(work, refused) {
    let credential;
    try {
        credential = await work();
    } catch (error) {
        throw new ApiError(0, { error: error.name === 'InvalidStateError' ? t`This device already has a passkey for your account.` : refused });
    }
    const { response } = credential, answer = { clientDataJSON: toText(response.clientDataJSON) };
    for (const name of ['attestationObject', 'authenticatorData', 'signature', 'userHandle']) if (response[name]) answer[name] = toText(response[name]);
    if (response.getTransports) answer.transports = response.getTransports();
    return JSON.stringify({ id: credential.id, rawId: toText(credential.rawId), type: credential.type, response: answer, clientExtensionResults: {} });
}

export const createPasskey = options => ask(() => navigator.credentials.create({
    publicKey: { ...options, challenge: toBytes(options.challenge), user: { ...options.user, id: toBytes(options.user.id) }, excludeCredentials: known(options.excludeCredentials) }
}), t`No passkey was created. Try again when you are ready.`);

export const usePasskey = options => ask(() => navigator.credentials.get({
    publicKey: { ...options, challenge: toBytes(options.challenge), allowCredentials: known(options.allowCredentials) }
}), t`No passkey was used. Try again, or use your password.`);

/** Lets the password manager drop a removed key, where the browser can pass that on. */
export const forgetPasskey = credentialId => window.PublicKeyCredential?.signalUnknownCredential?.({ rpId: location.hostname, credentialId }).catch(() => {});
