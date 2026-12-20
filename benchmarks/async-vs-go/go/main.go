package main

import (
	"fmt"
	"os"
	"runtime"
	"sync"
	"sync/atomic"
	"time"
)

func main() {
	w := os.Args[1]
	start := time.Now()
	var wg sync.WaitGroup
	switch w {
	case "spawn":
		n := 1000000
		var c int64
		wg.Add(n)
		for i := 0; i < n; i++ {
			go func() { runtime.Gosched(); atomic.AddInt64(&c, 1); wg.Done() }()
		}
		wg.Wait()
		if c != int64(n) { panic("count") }
	case "chan":
		n := 5000000
		ch := make(chan int, 128)
		done := make(chan int64)
		go func() { var s int64; for v := range ch { s += int64(v) }; done <- s }()
		for i := 0; i < n; i++ { ch <- i }
		close(ch)
		<-done
	case "block":
		n := 2000
		wg.Add(n)
		for i := 0; i < n; i++ {
			go func() { time.Sleep(50 * time.Millisecond); wg.Done() }()
		}
		wg.Wait()
	case "sleepers":
		n := 100000
		wg.Add(n)
		for i := 0; i < n; i++ {
			go func() { time.Sleep(time.Second); wg.Done() }()
		}
		wg.Wait()
	}
	fmt.Printf("%s %d ms\n", w, time.Since(start).Milliseconds())
}
