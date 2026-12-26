// Hệ thống chuyển đổi giao diện Sáng / Tối (Light & Dark Mode) lưu bền vững trong localStorage
(function () {
    const STORAGE_KEY = 'nexus-theme';

    function getTheme() {
        try {
            const saved = localStorage.getItem(STORAGE_KEY);
            if (saved === 'light' || saved === 'dark') return saved;
        } catch { }
        return 'dark';
    }

    function updateToggleButtons(theme) {
        const isLight = theme === 'light';
        document.querySelectorAll('[data-theme-toggle]').forEach(btn => {
            const icon = btn.querySelector('i');
            if (icon) {
                icon.className = isLight ? 'bi bi-moon-stars-fill' : 'bi bi-sun-fill';
            }
            const label = btn.querySelector('[data-theme-label]');
            if (label) {
                label.textContent = isLight ? 'Chế độ tối' : 'Chế độ sáng';
            }
            btn.title = isLight ? 'Chuyển sang chế độ tối' : 'Chuyển sang chế độ sáng';
            btn.setAttribute('aria-label', btn.title);
        });
    }

    function applyTheme(theme) {
        document.documentElement.setAttribute('data-theme', theme);
        try { localStorage.setItem(STORAGE_KEY, theme); } catch { }
        updateToggleButtons(theme);
    }

    // Hàm toàn cục gắn vào nút chuyển Sáng/Tối ở mọi layout
    window.toggleNexusTheme = function () {
        const current = document.documentElement.getAttribute('data-theme') || getTheme();
        const next = current === 'light' ? 'dark' : 'light';
        applyTheme(next);
    };

    // Đồng bộ icon khi DOM sẵn sàng
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', () => updateToggleButtons(getTheme()));
    } else {
        updateToggleButtons(getTheme());
    }
})();
