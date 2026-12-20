// Pembanding Rust: axum + tokio, endpoint JSON yang sama.
use axum::{http::StatusCode, routing::get, Json, Router};
use serde::Serialize;

#[derive(Serialize)]
struct Message {
    text: &'static str,
}

async fn json() -> Json<Message> {
    Json(Message { text: "Hello, World!" })
}

async fn live() -> StatusCode {
    StatusCode::OK
}

#[tokio::main]
async fn main() {
    let addr = std::env::var("BENCH_ADDR").unwrap_or_else(|_| "127.0.0.1:5083".to_string());
    let app = Router::new().route("/json", get(json)).route("/health/live", get(live));
    let listener = tokio::net::TcpListener::bind(&addr).await.expect("bind");
    axum::serve(listener, app).await.expect("serve");
}
