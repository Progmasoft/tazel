# SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
# SPDX-License-Identifier: MIT
# Fisher / Fish completion plugin for Tazel.

if command -sq tazel
    tazel shell-completion fish | source
end
