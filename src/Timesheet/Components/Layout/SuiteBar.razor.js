// The suite bar's two questions to the browser: is the tab hidden (no refresh then), and moving the focus to the
// page's main content after a message has been dismissed.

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
