window.clayUsersFields = {
    async checkPhoto(input, employeeId) {
        const url = new URL("PhotoUploader.ashx", document.baseURI);
        url.searchParams.set("uid", employeeId);
        url.searchParams.set("check", "1");
        const form = new FormData();
        form.append("photo", input.files[0]);
        const response = await fetch(url, { method: "POST", body: form, credentials: "same-origin" });
        return await response.json();
    },
    focus(index) {
        document.querySelector('#employee-english-' + index + ' input')?.focus();
    }
};
