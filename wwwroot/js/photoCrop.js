const selections = new WeakMap();

export function cancel(frame) {
    selections.get(frame)?.events.abort();
    selections.delete(frame);
    delete frame.dataset.drag;
    frame.querySelector(".users-photo-square").hidden = true;
    frame.classList.remove("is-cropping");
    frame.removeAttribute("tabindex");
}

export function start(frame) {
    cancel(frame);
    const image = frame.querySelector("img");
    if (!image.complete || image.naturalWidth !== 300 || !image.naturalHeight) return false;
    const square = frame.querySelector(".users-photo-square");
    const width = image.naturalWidth;
    const height = image.naturalHeight;
    const limit = Math.min(width, height);
    const events = new AbortController();
    const options = { signal: events.signal };
    const side = Math.max(1, Math.round(limit * 0.8));
    const state = {
        width, height, side, events,
        x: Math.round((width - side) / 2),
        y: Math.round((height - side) / 4)
    };
    selections.set(frame, state);
    const clamp = (n, max) => Math.min(max, Math.max(0, n));

    function render() {
        state.side = Math.max(1, Math.min(state.side, limit));
        state.x = clamp(state.x, width - state.side);
        state.y = clamp(state.y, height - state.side);
        square.style.left = 100 * state.x / width + "%";
        square.style.top = 100 * state.y / height + "%";
        square.style.width = 100 * state.side / width + "%";
        square.style.height = 100 * state.side / height + "%";
    }
    function position(event) {
        const rect = image.getBoundingClientRect();
        return {
            x: clamp(Math.round((event.clientX - rect.left) * width / rect.width), width),
            y: clamp(Math.round((event.clientY - rect.top) * height / rect.height), height)
        };
    }

    let drag;
    frame.addEventListener("pointerdown", event => {
        if (drag || !event.isPrimary || event.button !== 0) return;
        const corner = event.target.dataset?.corner;
        const mode = corner ? "resize" : event.target === square ? "move" : "draw";
        drag = {
            id: event.pointerId, mode, start: position(event),
            x: state.x, y: state.y, side: state.side,
            west: corner?.includes("w"), north: corner?.includes("n")
        };
        frame.focus({ preventScroll: true });
        frame.setPointerCapture(event.pointerId);
        frame.dataset.drag = mode;
        event.preventDefault();
    }, options);

    function update(event) {
        if (drag?.id !== event.pointerId) return;
        const point = position(event);
        const dx = point.x - drag.start.x;
        const dy = point.y - drag.start.y;
        if (drag.mode === "move") {
            state.x = drag.x + dx;
            state.y = drag.y + dy;
        } else if (drag.mode === "resize") {
            const fixedX = drag.west ? drag.x + drag.side : drag.x;
            const fixedY = drag.north ? drag.y + drag.side : drag.y;
            const max = Math.min(drag.west ? fixedX : width - fixedX, drag.north ? fixedY : height - fixedY);
            const delta = Math.abs(dx) >= Math.abs(dy) ? (drag.west ? -dx : dx) : (drag.north ? -dy : dy);
            state.side = Math.max(1, Math.min(max, drag.side + delta));
            state.x = drag.west ? fixedX - state.side : fixedX;
            state.y = drag.north ? fixedY - state.side : fixedY;
        } else {
            const size = Math.min(Math.abs(dx), Math.abs(dy));
            if (!size) return;
            state.x = dx < 0 ? drag.start.x - size : drag.start.x;
            state.y = dy < 0 ? drag.start.y - size : drag.start.y;
            state.side = size;
        }
        render();
    }

    function finish(event) {
        if (drag?.id !== event.pointerId) return;
        if (event.type === "pointerup") update(event);
        drag = null;
        delete frame.dataset.drag;
    }

    frame.addEventListener("pointermove", update, options);
    for (const type of ["pointerup", "pointercancel", "lostpointercapture"]) {
        frame.addEventListener(type, finish, options);
    }
    frame.addEventListener("keydown", event => {
        switch (event.key) {
            case "ArrowUp": state.y--; break;
            case "ArrowDown": state.y++; break;
            case "ArrowLeft": state.x--; break;
            case "ArrowRight": state.x++; break;
            case "+": case "=": state.side++; break;
            case "-": state.side--; break;
            default: return;
        }
        event.preventDefault();
        render();
    }, options);
    frame.classList.add("is-cropping");
    frame.tabIndex = 0;
    square.hidden = false;
    render();
    frame.focus();
    return true;
}

export function selection(frame) {
    const { width, height, x, y, side } = selections.get(frame);
    return { width, height, x, y, side };
}
