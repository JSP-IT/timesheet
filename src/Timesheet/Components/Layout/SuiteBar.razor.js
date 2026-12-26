// What the suite bar asks from the browser: is the tab hidden (no refresh then), moving the focus to the page's main
// content after a message has been dismissed, and following the language chosen in the suite.

export function hidden() {
    return document.visibilityState === "hidden";
}

export function focusMain() {
    const main = document.getElementById("main");
    if (main) {
        main.focus();
    }
    return true;
}

let typed = false;

/** Notes from now on whether the person has typed or chosen something on the page. */
export function watch() {
    for (const event of ["input", "change"]) {
        document.addEventListener(event, () => { typed = true; }, true);
    }
    return true;
}

const triedKey = "suite-language";

/**
 * Saves the language chosen in the suite for the person, when it is not the language of the page, and loads the page
 * again if that is allowed and nothing would be lost. True when the next page has to be loaded from the server instead.
 */
export async function followLanguage(language, reload) {
    try {
        if (language === document.documentElement.lang) {
            sessionStorage.removeItem(triedKey);
            return false;
        }
        // Tried already, and the page is still in the other language: never a loop.
        if (sessionStorage.getItem(triedKey) === language) {
            return false;
        }
        const token = document.querySelector('input[name="__RequestVerificationToken"]')?.value ?? "";
        const response = await fetch("/suite-bar/language", { method: "POST", body: new URLSearchParams({ __RequestVerificationToken: token }) });
        if (response.status !== 204) {
            return false;
        }
        sessionStorage.setItem(triedKey, language);
        if (!reload || typed || document.querySelector('dialog[open], [role="dialog"]')) {
            return true;
        }
        location.reload();
    } catch {
        // No session storage or no connection: the page stays as it is.
    }
    return false;
}
