#include "TA/SaberSharing.hpp"

#include "TA/Client.hpp"
#include "main.hpp"

#include "beatsaber-hook/shared/rapidjson/include/rapidjson/document.h"
#include "beatsaber-hook/shared/rapidjson/include/rapidjson/prettywriter.h"
#include "beatsaber-hook/shared/rapidjson/include/rapidjson/writer.h"
#include "beatsaber-hook/shared/rapidjson/include/rapidjson/stringbuffer.h"
#include "scotland2/shared/loader.hpp"

#include <algorithm>
#include <cctype>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <map>
#include <mutex>
#include <thread>

namespace TA::SaberSharing {
    namespace {
        // Where Qosmetics keeps its sabers and settings, see static-defines.hpp of Qosmetics-Core and Qosmetics-Sabers
        constexpr char const* kQosmeticsCoreConfig = "/sdcard/ModData/com.beatgames.beatsaber/Configs/qosmetics-core.json";
        constexpr char const* kQosmeticsProfiles = "/sdcard/ModData/com.beatgames.beatsaber/Mods/Qosmetics/Configs";
        constexpr char const* kQosmeticsWhackers = "/sdcard/ModData/com.beatgames.beatsaber/Mods/Qosmetics/Whackers";

        struct Settings {
            bool answered = false;
            std::string answeredVersion;
            bool defaultShare = false;
            bool share = false;
        };

        std::mutex settingsMutex;
        std::optional<Settings> settings;
        std::map<int, std::function<void()>> listeners;
        int nextListenerId = 1;

        std::string readFile(std::string const& path) {
            std::ifstream input(path, std::ios::binary);
            if (!input) return "";
            return std::string((std::istreambuf_iterator<char>(input)), std::istreambuf_iterator<char>());
        }

        bool readBool(rapidjson::Document const& document, char const* name, bool fallback) {
            auto it = document.FindMember(name);
            return it != document.MemberEnd() && it->value.IsBool() ? it->value.GetBool() : fallback;
        }

        std::string readString(rapidjson::Value const& object, char const* name) {
            if (!object.IsObject()) return "";
            auto it = object.FindMember(name);
            return it != object.MemberEnd() && it->value.IsString() ? std::string(it->value.GetString(), it->value.GetStringLength()) : "";
        }

        // Called with settingsMutex held
        Settings& loaded() {
            if (settings) return *settings;

            Settings value;
            rapidjson::Document document;
            auto text = readFile(kSettingsPath);
            if (!text.empty() && !document.Parse(text.c_str()).HasParseError() && document.IsObject()) {
                value.answered = readBool(document, "consentAnswered", false);
                value.answeredVersion = readString(document, "consentVersion");
                value.defaultShare = readBool(document, "defaultShareCustomSabers", false);
                value.share = readBool(document, "shareCustomSabers", value.defaultShare);
            }
            settings = value;
            PaperLogger.info("Saber sharing settings answered={} share={} default={}", value.answered, value.share, value.defaultShare);
            return *settings;
        }

        // Called with settingsMutex held
        void save(Settings const& value) {
            rapidjson::Document document;
            document.SetObject();
            auto& allocator = document.GetAllocator();
            document.AddMember("consentAnswered", value.answered, allocator);
            document.AddMember("consentVersion", rapidjson::Value(value.answeredVersion.c_str(), allocator), allocator);
            document.AddMember("defaultShareCustomSabers", value.defaultShare, allocator);
            document.AddMember("shareCustomSabers", value.share, allocator);

            rapidjson::StringBuffer buffer;
            rapidjson::PrettyWriter<rapidjson::StringBuffer> writer(buffer);
            document.Accept(writer);

            std::error_code error;
            std::filesystem::create_directories(std::filesystem::path(kSettingsPath).parent_path(), error);
            auto temporaryPath = std::string(kSettingsPath) + ".tmp";
            {
                std::ofstream output(temporaryPath, std::ios::binary | std::ios::trunc);
                output.write(buffer.GetString(), std::streamsize(buffer.GetSize()));
            }
            std::filesystem::rename(temporaryPath, kSettingsPath, error);
            if (error) PaperLogger.error("Could not save saber sharing settings: {}", error.message());
        }

        void notify() {
            std::vector<std::function<void()>> copies;
            {
                std::lock_guard lock(settingsMutex);
                for (auto const& [id, listener] : listeners) copies.push_back(listener);
            }
            for (auto const& listener : copies) {
                if (listener) listener();
            }
        }

        bool qosmeticsSabersLoaded() {
            for (auto const& mod : modloader::get_loaded()) {
                std::string id = mod.info.id;
                std::transform(id.begin(), id.end(), id.begin(), [](unsigned char c) { return std::tolower(c); });
                // "qosmetics-sabers", shown as Qosmetics Whackers
                if (id.find("qosmetics") != std::string::npos && (id.find("saber") != std::string::npos || id.find("whacker") != std::string::npos)) return true;
            }
            return false;
        }

        // The upload of one particular file. Replaced when the selected saber or the file changes
        struct Preparation {
            std::string key;
            std::shared_future<SaberReference> result;
        };

        std::mutex preparationMutex;
        std::optional<Preparation> preparation;

        std::shared_future<SaberReference> ready(SaberReference value) {
            std::promise<SaberReference> promise;
            promise.set_value(std::move(value));
            return promise.get_future().share();
        }

        // Runs on its own thread
        SaberReference hashAndUpload(SaberFile saber) {
            std::ifstream input(saber.path, std::ios::binary);
            if (!input) {
                PaperLogger.warn("Could not open saber '{}'", saber.path);
                return {};
            }
            std::vector<uint8_t> data((std::istreambuf_iterator<char>(input)), std::istreambuf_iterator<char>());
            if (data.empty() || data.size() > kMaxSaberSize) {
                PaperLogger.warn("Not sharing saber '{}', it is {} bytes", saber.fileName, data.size());
                return {};
            }

            auto guid = guidFromSha256(sha256(data.data(), data.size()));
            std::string message;
            std::string downloadUrl;
            if (!Client::instance().submitSaber(guid, saber.fileName, data, message, downloadUrl)) {
                PaperLogger.warn("Could not share saber '{}' ({}): {}", saber.fileName, guid, message);
                return {};
            }
            PaperLogger.info("Shared saber '{}' as {} (url '{}'): {}", saber.fileName, guid, downloadUrl, message);
            return SaberReference{
                .guid = guid,
                .fileName = saber.fileName,
                .url = downloadUrl,
                .endpoint = endpointFromUrl(downloadUrl),
            };
        }
    }

    std::string SaberReference::toJson() const {
        rapidjson::Document document;
        document.SetObject();
        auto& allocator = document.GetAllocator();
        if (!guid.empty()) document.AddMember("guid", rapidjson::Value(guid.c_str(), allocator), allocator);
        if (!fileName.empty()) document.AddMember("fileName", rapidjson::Value(fileName.c_str(), allocator), allocator);
        if (!url.empty()) document.AddMember("url", rapidjson::Value(url.c_str(), allocator), allocator);
        if (!endpoint.empty()) document.AddMember("endpoint", rapidjson::Value(endpoint.c_str(), allocator), allocator);

        rapidjson::StringBuffer buffer;
        rapidjson::Writer<rapidjson::StringBuffer> writer(buffer);
        document.Accept(writer);
        return std::string(buffer.GetString(), buffer.GetSize());
    }

    std::string endpointFromUrl(std::string const& url) {
        if (url.empty()) return "";
        auto slash = url.find_last_of('/');
        return slash == std::string::npos ? url : url.substr(0, slash + 1);
    }

    bool consentNeeded() {
        std::lock_guard lock(settingsMutex);
        return !loaded().answered;
    }

    void answerConsent(bool share) {
        {
            std::lock_guard lock(settingsMutex);
            auto& value = loaded();
            value.answered = true;
            value.answeredVersion = VERSION;
            value.defaultShare = share;
            value.share = share;
            save(value);
        }
        PaperLogger.info("Saber sharing question answered share={}", share);
        notify();
        if (share) prepare();
    }

    bool enabled() {
        std::lock_guard lock(settingsMutex);
        auto& value = loaded();
        return value.answered && value.share;
    }

    void setEnabled(bool enabled) {
        {
            std::lock_guard lock(settingsMutex);
            auto& value = loaded();
            if (value.share == enabled) return;
            value.share = enabled;
            save(value);
        }
        PaperLogger.info("Share Custom Sabers modifier set to {}", enabled);
        notify();
        if (enabled) prepare();
    }

    int addListener(std::function<void()> listener) {
        std::lock_guard lock(settingsMutex);
        auto id = nextListenerId++;
        listeners[id] = std::move(listener);
        return id;
    }

    void removeListener(int id) {
        std::lock_guard lock(settingsMutex);
        listeners.erase(id);
    }

    std::optional<SaberFile> currentSaber() {
        if (!qosmeticsSabersLoaded()) return std::nullopt;

        // Qosmetics keeps a profile per user, qosmetics-core.json says which one is in use
        std::string profile = "Default";
        rapidjson::Document core;
        auto coreText = readFile(kQosmeticsCoreConfig);
        if (!coreText.empty() && !core.Parse(coreText.c_str()).HasParseError()) {
            auto name = readString(core, "lastUsedConfig");
            if (!name.empty()) profile = name;
        }

        rapidjson::Document config;
        auto configText = readFile(std::string(kQosmeticsProfiles) + "/" + profile + ".json");
        if (configText.empty() || config.Parse(configText.c_str()).HasParseError() || !config.IsObject()) return std::nullopt;

        auto whackerConfig = config.FindMember("whackerConfig");
        if (whackerConfig == config.MemberEnd()) return std::nullopt;

        // The file name without its extension, empty or "Default" for the game's own sabers
        auto name = readString(whackerConfig->value, "lastUsedWhacker");
        if (name.empty() || name == "Default" || name.find('/') != std::string::npos || name.find("..") != std::string::npos) return std::nullopt;

        auto fileName = name + ".whacker";
        auto path = std::string(kQosmeticsWhackers) + "/" + fileName;
        std::error_code error;
        if (!std::filesystem::is_regular_file(path, error)) return std::nullopt;
        return SaberFile{.path = path, .fileName = fileName};
    }

    std::shared_future<SaberReference> referenceForReplay() {
        if (!enabled()) return ready({});

        auto saber = currentSaber();
        if (!saber) return ready({});

        // The same file keeps its upload, a changed one (another selection, or the file replaced) starts again
        std::error_code error;
        auto size = std::filesystem::file_size(saber->path, error);
        auto modified = std::filesystem::last_write_time(saber->path, error).time_since_epoch().count();
        auto key = saber->path + "|" + std::to_string(static_cast<unsigned long long>(size)) + "|" + std::to_string(static_cast<long long>(modified));

        std::lock_guard lock(preparationMutex);
        if (preparation && preparation->key == key) {
            auto& result = preparation->result;
            bool failed = result.wait_for(std::chrono::seconds(0)) == std::future_status::ready && !result.get().hasGuid();
            if (!failed) return result;
        }

        auto promise = std::make_shared<std::promise<SaberReference>>();
        preparation = Preparation{.key = key, .result = promise->get_future().share()};
        PaperLogger.info("Preparing saber '{}' for sharing", saber->fileName);
        std::thread([promise, saber = *saber] {
            SaberReference reference;
            try {
                reference = hashAndUpload(saber);
            } catch (std::exception const& e) {
                PaperLogger.error("Sharing saber '{}' failed: {}", saber.fileName, e.what());
            }
            promise->set_value(reference);
        }).detach();
        return preparation->result;
    }

    std::optional<SaberReference> completedReference() {
        std::lock_guard lock(preparationMutex);
        if (!preparation) return std::nullopt;
        auto& result = preparation->result;
        if (result.wait_for(std::chrono::seconds(0)) != std::future_status::ready) return std::nullopt;
        auto reference = result.get();
        if (!reference.hasGuid()) return std::nullopt;
        return reference;
    }

    void prepare() {
        if (!Client::instance().connected()) return;
        referenceForReplay();
    }
}
