#pragma once

#include "MetalToolsMdns.h"
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/task.h>

class PanelDiscovery {
public:
  enum class Status { Found, NotFound, Multiple, Failed };
  struct Result {
    Status status;
    uint32_t address;
    uint16_t port;
    esp_err_t error;
  };

  bool Start(const String& hostname, MetalTools::MdnsDiscovery::Logger logger) {
    this->logger = logger;
    if (!initialized) initialized = discovery.Begin(hostname.c_str());
    if (!initialized) return false;
    if (!queue) queue = xQueueCreate(1, sizeof(Result));
    return queue && xTaskCreate(Browse, "ArcDiscovery", 4096, this, 1, nullptr) == pdPASS;
  }

  bool Take(Result& result) { return queue && xQueueReceive(queue, &result, 0) == pdTRUE; }

private:
  static void Browse(void* context) {
    auto& self = *static_cast<PanelDiscovery*>(context);
    {
      auto answer = self.discovery.Find("_arcpanel", "_tcp");
      Result result{Status::NotFound, 0, 0, answer.error};
      if (answer.error != ESP_OK) result.status = Status::Failed;
      else {
        if (self.logger) {
          for (const auto& endpoint : answer.endpoints) {
            self.logger("Discovered " + endpoint.instance + " at " +
                        endpoint.address.toString() + ":" + String(endpoint.port));
          }
        }
        const MetalTools::MdnsEndpoint* selected = nullptr;
        for (const auto& endpoint : answer.endpoints) {
#ifdef ARC_SERVER_INSTANCE
          if (endpoint.instance != ARC_SERVER_INSTANCE) continue;
#endif
          if (selected && (selected->instance != endpoint.instance
                        || selected->host != endpoint.host || selected->port != endpoint.port)) {
            result.status = Status::Multiple;
            break;
          }
          if (!selected) {
            selected = &endpoint;
            result = {Status::Found, static_cast<uint32_t>(endpoint.address), endpoint.port, ESP_OK};
          }
        }
      }
      xQueueSend(self.queue, &result, 0);
    }
    vTaskDelete(nullptr);
  }

  MetalTools::MdnsDiscovery discovery;
  MetalTools::MdnsDiscovery::Logger logger = nullptr;
  QueueHandle_t queue = nullptr;
  bool initialized = false;
};
