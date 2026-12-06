#pragma once

namespace reactive {
// Installs Reactive's hooks and fixes its bundle type names. Call from late_load, after custom_types::Register::AutoRegister().
void Init();
}
