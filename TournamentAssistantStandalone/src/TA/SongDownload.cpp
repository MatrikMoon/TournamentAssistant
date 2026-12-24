#include "TA/SongDownload.hpp"

#include "libcurl/shared/curl.h"
#include "zip.h"

#include <algorithm>
#include <cctype>
#include <chrono>
#include <filesystem>
#include <mutex>
#include <thread>

namespace fs = std::filesystem;

namespace TA::SongDownload {
    namespace {
        // Maps can come from a coordinator-provided host, so don't let one response eat all the Quest's memory
        constexpr size_t kMaxDownloadSize = 256u * 1024u * 1024u;

        std::string toLower(std::string value) {
            std::transform(value.begin(), value.end(), value.begin(), [](unsigned char c) { return char(std::tolower(c)); });
            return value;
        }

        std::string toUpper(std::string value) {
            std::transform(value.begin(), value.end(), value.begin(), [](unsigned char c) { return char(std::toupper(c)); });
            return value;
        }

        size_t collect(void* contents, size_t size, size_t count, void* userdata) {
            auto* out = static_cast<std::string*>(userdata);
            if (out->size() + size * count > kMaxDownloadSize) return 0;
            out->append(static_cast<char*>(contents), size * count);
            return size * count;
        }

        bool looksLikeZip(std::string const& data) {
            return data.size() >= 4 && data[0] == 'P' && data[1] == 'K' && data[2] == 3 && data[3] == 4;
        }

        struct Fetch {
            CURLcode result = CURLE_OK;
            long status = 0;
            std::string body;
        };

        Fetch fetch(std::string const& url, Options const& options) {
            static std::once_flag curlInitialized;
            std::call_once(curlInitialized, [] { curl_global_init(CURL_GLOBAL_DEFAULT); });

            Fetch fetched;
            auto* curl = curl_easy_init();
            if (!curl) {
                fetched.result = CURLE_FAILED_INIT;
                return fetched;
            }
            curl_easy_setopt(curl, CURLOPT_URL, url.c_str());
            curl_easy_setopt(curl, CURLOPT_FOLLOWLOCATION, 1L);
            curl_easy_setopt(curl, CURLOPT_MAXREDIRS, 5L);
            // Timeouts would otherwise be signals, which aren't safe with the game's other threads
            curl_easy_setopt(curl, CURLOPT_NOSIGNAL, 1L);
            curl_easy_setopt(curl, CURLOPT_CONNECTTIMEOUT, options.connectTimeoutSeconds);
            curl_easy_setopt(curl, CURLOPT_LOW_SPEED_LIMIT, options.stallBytesPerSecond);
            curl_easy_setopt(curl, CURLOPT_LOW_SPEED_TIME, options.stallSeconds);
            curl_easy_setopt(curl, CURLOPT_TIMEOUT, options.totalTimeoutSeconds);
            // The headset has no root certificates curl can find, see systemCaBundle in Client.cpp. A broken zip is caught below
            curl_easy_setopt(curl, CURLOPT_SSL_VERIFYPEER, 0L);
            curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, collect);
            curl_easy_setopt(curl, CURLOPT_WRITEDATA, &fetched.body);
            curl_easy_setopt(curl, CURLOPT_USERAGENT, "TournamentAssistant Standalone");
            fetched.result = curl_easy_perform(curl);
            curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &fetched.status);
            curl_easy_cleanup(curl);
            return fetched;
        }

        bool hasInfoFile(fs::path const& folder) {
            std::error_code error;
            for (auto const& entry : fs::directory_iterator(folder, error)) {
                if (entry.is_regular_file(error) && toLower(entry.path().filename().string()) == "info.dat") return true;
            }
            return false;
        }

        // The folder that holds Info.dat: the extracted folder itself, or the one folder inside it
        fs::path mapRoot(fs::path const& extracted) {
            if (hasInfoFile(extracted)) return extracted;
            std::error_code error;
            std::vector<fs::path> folders;
            size_t files = 0;
            for (auto const& entry : fs::directory_iterator(extracted, error)) {
                if (entry.is_directory(error)) folders.push_back(entry.path());
                else files++;
            }
            if (folders.size() == 1 && files == 0 && hasInfoFile(folders.front())) return folders.front();
            return extracted;
        }
    }

    std::vector<std::string> candidateUrls(std::string const& hash, std::string const& customHostUrl, std::string const& beatSaverUrl) {
        std::vector<std::string> urls;
        auto add = [&](std::string url) {
            if (!url.empty() && std::find(urls.begin(), urls.end(), url) == urls.end()) urls.push_back(std::move(url));
        };
        if (!customHostUrl.empty()) add(customHostUrl + toUpper(hash) + ".zip");
        add(beatSaverUrl);
        add("https://r2cdn.beatsaver.com/" + toLower(hash) + ".zip");
        add("https://cdn.beatsaver.com/" + toLower(hash) + ".zip");
        return urls;
    }

    Result downloadZip(std::vector<std::string> const& urls, Options const& options) {
        Result result;
        result.error = "No download link for this map";
        for (auto const& url : urls) {
            for (size_t attempt = 0; attempt <= options.retryDelaysMs.size(); attempt++) {
                if (attempt > 0) std::this_thread::sleep_for(std::chrono::milliseconds(options.retryDelaysMs[attempt - 1]));

                auto started = std::chrono::steady_clock::now();
                auto fetched = fetch(url, options);
                auto seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
                auto line = url + " try " + std::to_string(attempt + 1) + ": ";

                if (fetched.result != CURLE_OK) {
                    // A cut-off transfer can still have a 200 status, so partial data is never taken
                    result.error = curl_easy_strerror(fetched.result);
                    result.attempts.push_back(line + result.error + " after " + std::to_string(int(seconds * 1000)) + " ms");
                    continue;
                }
                if (fetched.status == 404) {
                    result.error = "The map isn't on " + url;
                    result.attempts.push_back(line + "404");
                    break;
                }
                if (fetched.status != 200) {
                    result.error = "The download answered " + std::to_string(fetched.status);
                    result.attempts.push_back(line + "status " + std::to_string(fetched.status));
                    continue;
                }
                if (!looksLikeZip(fetched.body)) {
                    result.error = "The download wasn't a zip file";
                    result.attempts.push_back(line + "not a zip (" + std::to_string(fetched.body.size()) + " bytes)");
                    continue;
                }

                result.attempts.push_back(line + "ok, " + std::to_string(fetched.body.size()) + " bytes in " + std::to_string(int(seconds * 1000)) + " ms");
                result.ok = true;
                result.url = url;
                result.zip = std::move(fetched.body);
                result.error.clear();
                return result;
            }
        }
        return result;
    }

    bool install(std::string const& zip, std::string const& stagingFolder, std::string const& targetFolder, std::string& error) {
        std::error_code fileError;
        fs::path staging(stagingFolder);
        fs::path target(targetFolder);

        fs::remove_all(staging, fileError);
        fs::create_directories(staging, fileError);
        if (fileError) {
            error = "Couldn't make a folder for the download: " + fileError.message();
            return false;
        }

        int unused = 0;
        auto status = zip_stream_extract(zip.data(), zip.size(), staging.string().c_str(), +[](char const*, void*) -> int { return 0; }, &unused);
        if (status != 0) {
            fs::remove_all(staging, fileError);
            error = "The map's zip couldn't be extracted (" + std::to_string(status) + ")";
            return false;
        }

        auto root = mapRoot(staging);
        if (!hasInfoFile(root)) {
            fs::remove_all(staging, fileError);
            error = "The map's zip has no Info.dat";
            return false;
        }

        // Only a map SongCore couldn't find gets downloaded, so anything already in the target folder is a broken copy
        fs::remove_all(target, fileError);
        fs::create_directories(target.parent_path(), fileError);
        fileError.clear();
        fs::rename(root, target, fileError);
        if (fileError) {
            // Staging and target on different filesystems
            fileError.clear();
            fs::copy(root, target, fs::copy_options::recursive | fs::copy_options::overwrite_existing, fileError);
            if (fileError) {
                fs::remove_all(target, fileError);
                fs::remove_all(staging, fileError);
                error = "Couldn't move the map into place";
                return false;
            }
        }
        fs::remove_all(staging, fileError);
        return true;
    }
}
