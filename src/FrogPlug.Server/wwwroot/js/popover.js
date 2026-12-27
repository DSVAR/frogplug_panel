(() => {
    const selector = ".action-menu[popover]";
    const edge = 12;
    const gap = 6;

    function position(menu) {
        if (!menu.matches(":popover-open")) return;
        const trigger = menu.previousElementSibling;
        if (!trigger?.isConnected) return menu.hidePopover();
        const rect = trigger.getBoundingClientRect();
        const view = window.visualViewport;
        const left = (view?.offsetLeft ?? 0) + edge;
        const top = (view?.offsetTop ?? 0) + edge;
        const right = left + (view?.width ?? document.documentElement.clientWidth) - 2 * edge;
        const bottom = top + (view?.height ?? document.documentElement.clientHeight) - 2 * edge;
        menu.style.maxWidth = Math.max(0, right - left) + "px";
        menu.style.maxHeight = "none";
        const size = menu.getBoundingClientRect();
        const below = bottom - rect.bottom - gap;
        const above = rect.top - gap - top;
        const up = below < size.height && above > below;
        const available = Math.max(0, up ? above : below);
        menu.style.maxHeight = available + "px";
        menu.style.left = Math.max(left, Math.min(rect.right - size.width, right - size.width)) + "px";
        menu.style.top = (up ? rect.top - gap - Math.min(size.height, available) : rect.bottom + gap) + "px";
    }

    document.addEventListener("beforetoggle", event => {
        const menu = event.target;
        if (event.newState !== "open" || !menu.matches(selector)) return;
        requestAnimationFrame(() => {
            position(menu);
            menu.scrollTop = 0;
        });
    }, true);

    document.addEventListener("click", event => {
        const menu = event.target.closest(".action-menu[popover] button")?.closest(selector);
        if (menu?.matches(":popover-open")) menu.hidePopover();
    }, true);

    document.addEventListener("scroll", event => {
        const menu = document.querySelector(selector + ":popover-open");
        if (menu && !menu.contains(event.target)) menu.hidePopover();
    }, true);

    const reposition = () => document.querySelectorAll(selector + ":popover-open").forEach(position);
    window.addEventListener("resize", reposition);
    window.visualViewport?.addEventListener("resize", reposition);
    window.visualViewport?.addEventListener("scroll", reposition);
})();
