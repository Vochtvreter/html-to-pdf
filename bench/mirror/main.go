package main

import (
	"flag"
	"net/http"
	"sync/atomic"
	"time"
	"log"
)

func main() {
	root := flag.String("root", "./mirror-data", "")
	addr := flag.String("addr", "127.0.0.1:8099", "")
	delay := flag.Duration("delay", 0, "per-request latency")
	cache := flag.Bool("cache", false, "make images cacheable")
	flag.Parse()
	var n atomic.Int64
	fs := http.FileServer(http.Dir(*root))
	http.HandleFunc("/stats", func(w http.ResponseWriter, r *http.Request) { w.Write([]byte(time.Now().String())); log.Printf("requests=%d", n.Load()) })
	http.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		n.Add(1)
		if *delay > 0 { time.Sleep(*delay) }
		if r.URL.Path == "/reports/report" { r.URL.Path = "/reports/report.html"; w.Header().Set("Cache-Control", "no-cache, no-store") }
		// mimic origin: no cache validators on images
		if *cache && r.URL.Path != "/reports/report" { w.Header().Set("Cache-Control", "public, max-age=86400") }
		fs.ServeHTTP(noLM{w}, r)
	})
	log.Fatal(http.ListenAndServe(*addr, nil))
}

type noLM struct{ http.ResponseWriter }
func (n noLM) WriteHeader(c int) { n.Header().Del("Last-Modified"); n.ResponseWriter.WriteHeader(c) }
func (n noLM) Write(b []byte) (int, error) { n.Header().Del("Last-Modified"); return n.ResponseWriter.Write(b) }
