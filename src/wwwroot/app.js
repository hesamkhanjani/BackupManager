window.bm = {
    toggleTheme() {
        const root = document.documentElement;
        const current = root.dataset.theme
            || (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
        const next = current === "dark" ? "light" : "dark";
        root.dataset.theme = next;
        document.cookie = `bm-theme=${next}; path=/; max-age=31536000; samesite=lax`;
    },

    fileInfo(inputId) {
        const f = document.getElementById(inputId)?.files?.[0];
        return f ? { name: f.name, size: f.size } : null;
    },

    clearFile(inputId) {
        const input = document.getElementById(inputId);
        if (input) input.value = "";
    },

    upload(serviceId, inputId, note, dotnet) {
        const file = document.getElementById(inputId)?.files?.[0];
        if (!file) return false;

        const form = new FormData();
        form.append("note", note);
        form.append("file", file, file.name);

        const xhr = new XMLHttpRequest();
        let last = 0;
        xhr.open("POST", `api/services/${serviceId}/upload`);
        xhr.upload.onprogress = (e) => {
            const now = Date.now();
            if (!e.lengthComputable || (now - last < 250 && e.loaded < e.total)) return;
            last = now;
            dotnet.invokeMethodAsync("OnUploadProgress", e.loaded, e.total);
        };
        xhr.onload = () => dotnet.invokeMethodAsync("OnUploadDone", xhr.status, xhr.responseText || "");
        xhr.onerror = () => dotnet.invokeMethodAsync("OnUploadDone", 0, "");
        xhr.onabort = () => dotnet.invokeMethodAsync("OnUploadDone", 0, "");
        xhr.send(form);
        window.bm._xhr = xhr;
        return true;
    },

    abortUpload() {
        window.bm._xhr?.abort();
    },
};
