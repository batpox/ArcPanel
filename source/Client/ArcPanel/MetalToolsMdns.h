#pragma once

#include <Arduino.h>
#include <ESPmDNS.h>
#include <esp_err.h>
#include <memory>
#include <vector>

namespace MetalTools {

struct MdnsEndpoint {
  String instance;
  String host;
  IPAddress address;
  uint16_t port;
};

struct MdnsResult {
  esp_err_t error;
  std::vector<MdnsEndpoint> endpoints;
};

class MdnsDiscovery {
public:
  using Logger = void (*)(const String&);

  MdnsDiscovery& WithTimeout(uint32_t milliseconds) {
    timeout = milliseconds;
    return *this;
  }

  MdnsDiscovery& WithLogger(Logger callback) {
    logger = callback;
    return *this;
  }

  bool Begin(const char* hostname) {
    bool started = MDNS.begin(hostname);
    if (!started && logger) logger("mDNS initialization failed");
    return started;
  }

  bool Advertise(const char* service, const char* transport, uint16_t port) {
    bool registered = MDNS.addService(service, transport, port);
    if (!registered && logger) logger("mDNS announcement failed");
    return registered;
  }

  // Supply DNS-SD labels such as "_arcpanel" and "_tcp".
  MdnsResult Find(const char* service, const char* transport) const {
    mdns_result_t* records = nullptr;
    esp_err_t error = mdns_query_ptr(service, transport, timeout, 20, &records);
    std::unique_ptr<mdns_result_t, decltype(&mdns_query_results_free)> lease(records, mdns_query_results_free);
    MdnsResult result{error, {}};
    if (error != ESP_OK) {
      if (logger) logger(String("mDNS browse failed: ") + esp_err_to_name(error));
      return result;
    }

    for (auto* record = records; record != nullptr; record = record->next) {
      if (!record->instance_name || !record->hostname || record->port == 0) continue;
      for (auto* address = record->addr; address != nullptr; address = address->next) {
        if (address->addr.type != MDNS_IP_PROTOCOL_V4) continue;
        IPAddress ip(address->addr.u_addr.ip4.addr);
        if (ip == IPAddress(0, 0, 0, 0)) continue;
        result.endpoints.push_back({record->instance_name, record->hostname, ip, record->port});
      }
    }

    if (logger) logger(String("mDNS resolved IPv4 endpoints: ") + result.endpoints.size());
    return result;
  }

private:
  uint32_t timeout = 1500;
  Logger logger = nullptr;
};

} // namespace MetalTools
