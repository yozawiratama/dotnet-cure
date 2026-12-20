// Pembanding Go: net/http pustaka standar, endpoint JSON yang sama.
package main

import (
	"encoding/json"
	"log"
	"net/http"
	"os"
)

type message struct {
	Text string `json:"text"`
}

func main() {
	addr := "127.0.0.1:5082"
	if v := os.Getenv("BENCH_ADDR"); v != "" {
		addr = v
	}
	http.HandleFunc("/json", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		_ = json.NewEncoder(w).Encode(message{Text: "Hello, World!"})
	})
	http.HandleFunc("/health/live", func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusOK)
	})
	log.Fatal(http.ListenAndServe(addr, nil))
}
