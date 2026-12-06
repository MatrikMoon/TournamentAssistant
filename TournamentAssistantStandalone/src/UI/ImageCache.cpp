#include "TA/UI/ImageCache.hpp"

#include "TA/Constants.hpp"
#include "main.hpp"

#include "UnityEngine/Object.hpp"
#include "UnityEngine/Texture2D.hpp"

#include "beatsaber-hook/shared/utils/typedefs-wrappers.hpp"
#include "bsml/shared/BSML-Lite/Creation/Image.hpp"
#include "bsml/shared/BSML/MainThreadScheduler.hpp"
#include "libcurl/shared/curl.h"

#include <map>
#include <mutex>
#include <thread>
#include <vector>

namespace TA::UI::ImageCache {
    namespace {
        // Over this, an image is almost certainly not a cover or logo, and decoding it would only waste memory
        constexpr size_t kMaxImageBytes = 8 * 1024 * 1024;

        struct Entry {
            SafePtrUnity<UnityEngine::Sprite> sprite;
            SafePtrUnity<UnityEngine::Texture2D> texture;
            bool failed = false;
            std::vector<std::function<void(UnityEngine::Sprite*)>> waiters;
        };

        // main thread only
        std::map<std::string, Entry> entries;
        uint64_t generation = 0;

        size_t curlWrite(void* contents, size_t size, size_t nmemb, void* userdata) {
            auto* out = static_cast<std::string*>(userdata);
            if (out->size() + size * nmemb > kMaxImageBytes) return 0;
            out->append(static_cast<char*>(contents), size * nmemb);
            return size * nmemb;
        }

        long download(std::string const& url, std::string& data) {
            static std::once_flag curlInitFlag;
            std::call_once(curlInitFlag, [] { curl_global_init(CURL_GLOBAL_DEFAULT); });

            auto* curl = curl_easy_init();
            if (!curl) return 0;
            curl_easy_setopt(curl, CURLOPT_URL, url.c_str());
            curl_easy_setopt(curl, CURLOPT_FOLLOWLOCATION, 1L);
            curl_easy_setopt(curl, CURLOPT_TIMEOUT, 45L);
            curl_easy_setopt(curl, CURLOPT_SSL_VERIFYPEER, false);
            curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, curlWrite);
            curl_easy_setopt(curl, CURLOPT_WRITEDATA, &data);
            curl_easy_setopt(curl, CURLOPT_USERAGENT, "TournamentAssistant Standalone");
            auto result = curl_easy_perform(curl);
            long httpCode = 0;
            curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &httpCode);
            if (result != CURLE_OK) PaperLogger.warn("Image download failed url='{}' curl='{}'", url, curl_easy_strerror(result));
            curl_easy_cleanup(curl);
            return result == CURLE_OK ? httpCode : 0;
        }

        void finish(std::string const& url, uint64_t requestGeneration, std::vector<uint8_t> bytes) {
            if (requestGeneration != generation) return;
            auto it = entries.find(url);
            if (it == entries.end()) return;

            UnityEngine::Sprite* sprite = bytes.empty() ? nullptr : BSML::Lite::VectorToSprite(bytes);
            auto& entry = it->second;
            if (sprite) {
                entry.sprite = sprite;
                entry.texture = sprite->get_texture().unsafePtr();
            } else {
                entry.failed = true;
                PaperLogger.warn("Image could not be decoded url='{}' bytes={}", url, bytes.size());
            }

            // moved out first, because a callback can request an image again
            auto waiters = std::move(entry.waiters);
            entry.waiters.clear();
            for (auto& waiter : waiters) waiter(sprite);
        }
    }

    std::shared_ptr<reactive::State<int>> Generation() {
        static auto state = std::make_shared<reactive::State<int>>(0);
        return state;
    }

    std::string TournamentFileUrl(std::string const& imageId) {
        if (imageId.empty()) return {};
        if (imageId.starts_with("http://") || imageId.starts_with("https://")) return imageId;
        return "https://" + std::string(TA::kServerHost) + ":" + std::to_string(TA::kMasterApiPort) + "/api/file/" + imageId;
    }

    void Load(std::string const& url, std::function<void(UnityEngine::Sprite*)> callback) {
        if (url.empty()) {
            if (callback) callback(nullptr);
            return;
        }

        auto& entry = entries[url];
        if (entry.sprite) {
            if (callback) callback(entry.sprite.ptr());
            return;
        }
        if (entry.failed) {
            if (callback) callback(nullptr);
            return;
        }

        if (callback) entry.waiters.push_back(std::move(callback));
        if (entry.waiters.size() > 1) return;

        std::thread([url, requestGeneration = generation] {
            std::string data;
            auto status = download(url, data);
            std::vector<uint8_t> bytes;
            if (status == 200 && !data.empty()) bytes.assign(data.begin(), data.end());
            else PaperLogger.warn("Image download failed url='{}' status={} bytes={}", url, status, data.size());

            BSML::MainThreadScheduler::Schedule([url, requestGeneration, bytes = std::move(bytes)]() mutable {
                finish(url, requestGeneration, std::move(bytes));
            });
        }).detach();
    }

    void Clear() {
        if (entries.empty()) return;
        PaperLogger.info("Clearing {} cached UI images", entries.size());

        std::vector<SafePtrUnity<UnityEngine::Object>> retired;
        for (auto& [url, entry] : entries) {
            if (entry.sprite) retired.emplace_back(static_cast<UnityEngine::Object*>(entry.sprite.ptr()));
            if (entry.texture) retired.emplace_back(static_cast<UnityEngine::Object*>(entry.texture.ptr()));
        }
        entries.clear();
        ++generation;

        // Images react to this when Reactive flushes before the frame is drawn. Destroying a little later
        // means nothing is ever drawn with a sprite that's already gone
        auto state = Generation();
        state->SetValue(state->Value() + 1);

        BSML::MainThreadScheduler::ScheduleAfterTime(0.5f, [retired = std::move(retired)] {
            for (auto const& object : retired) {
                if (object) UnityEngine::Object::Destroy(object.ptr());
            }
        });
    }
}
