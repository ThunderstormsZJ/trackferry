use serde::Deserialize;
use serde_json::{json, Value};

use crate::error::TfResult;
use crate::models::AudioQuality;
use crate::routing::{client_route_plan, server_identity_matches, ClientRouteRequest};
use crate::sources::SourceCatalog;

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
enum Request {
    Contract,
    Identity {
        expected: String,
        actual: String,
    },
    Route(ClientRouteRequest),
    Alarm {
        all: bool,
        devices: Vec<String>,
        device: Option<String>,
    },
    Playlist {
        can_manage: Option<bool>,
    },
    Quality {
        weak: bool,
        requested: Option<AudioQuality>,
        manual: Option<AudioQuality>,
        route: QualityRoute,
        lan: AudioQuality,
        wan: AudioQuality,
    },
    Source {
        source: String,
        origin: Option<String>,
        label: Option<String>,
    },
    Origin {
        origin: String,
    },
    LibraryRetry {
        failed_attempts: usize,
    },
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum QualityRoute {
    Lan,
    Wan,
    Sandbox,
    Offline,
}

pub(crate) fn call(command: &str) -> TfResult<Value> {
    let response = match serde_json::from_str(command)? {
        Request::Contract => json!(2),
        Request::Identity { expected, actual } => {
            json!(server_identity_matches(&expected, &actual))
        }
        Request::Route(request) => serde_json::to_value(client_route_plan(request))?,
        Request::Alarm {
            all,
            devices,
            device,
        } => json!(crate::models::alarm_access(
            all,
            &devices,
            device.as_deref()
        )),
        Request::Playlist { can_manage } => json!(can_manage.unwrap_or(true)),
        Request::Quality {
            weak,
            requested,
            manual,
            route,
            lan,
            wan,
        } => json!(if weak {
            AudioQuality::Kbps128
        } else {
            requested.or(manual).unwrap_or(match route {
                QualityRoute::Lan => lan,
                QualityRoute::Wan => wan,
                QualityRoute::Sandbox => AudioQuality::Original,
                QualityRoute::Offline => AudioQuality::Kbps192,
            })
        }),
        Request::Source {
            source,
            origin,
            label,
        } => json!(SourceCatalog::client_display_name(
            &source,
            origin.as_deref(),
            label.as_deref()
        )),
        Request::Origin { origin } => {
            json!(SourceCatalog::origin_label(&origin.trim().to_ascii_lowercase()).is_some())
        }
        Request::LibraryRetry { failed_attempts } => json!(match failed_attempts {
            1 => 250,
            2 => 500,
            _ => -1,
        }),
    };
    Ok(response)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_policy_vectors_match() {
        let vectors: Vec<Value> =
            serde_json::from_str(include_str!("../../../testdata/policy_cases.json")).unwrap();
        for vector in vectors {
            let result = call(&vector["request"].to_string());
            if vector["error"] == true {
                assert!(result.is_err(), "{}", vector["name"]);
            } else {
                assert_eq!(result.unwrap(), vector["expected"], "{}", vector["name"]);
            }
        }
    }
}
