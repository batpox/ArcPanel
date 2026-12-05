#pragma once
// Copy this template to Secrets.h in the same folder as ArcPanel.ino.
// Secrets.h is intentionally excluded from Git.
#define WIFI_SSID "YOUR_WIFI_NAME"
#define WIFI_PASSWORD "YOUR_WIFI_PASSWORD"

// Optional. Required only to pick among multiple advertised ArcServers.
// #define ARC_SERVER_INSTANCE "House ArcServer"

// Optional legacy endpoint used when discovery finds no usable result.
// #define SERVER_IP "192.168.1.100"
// #define ARC_SERVER_FALLBACK_PORT 5000

// Optional room fallback shown while the live setpoint is unavailable.
// Set the value for this installation in Fahrenheit (50–85).
// #define ARC_OFFLINE_SETPOINT_F 60.0f
