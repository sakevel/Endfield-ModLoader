#pragma once
#include <filesystem>

namespace zml {
// Verifies the installation and asks its own launcher to consume one
// start gesture. Never takes a command line or handles login data.
void official_launch(const std::filesystem::path& root,
                     const std::filesystem::path& game, bool dry);
}
