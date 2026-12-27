import { afterEach, describe, expect, test } from "vite-plus/test";
import { render, screen, cleanup, fireEvent } from "@testing-library/react";
import { useState } from "react";
import { Link, MemoryRouter, Route, Routes, useParams } from "react-router";
import { RouteBoundary } from "./ErrorBoundary";

afterEach(cleanup);

describe("a page that serves several paths", () => {
  test("keeps its state when only the route's parameter changes", () => {
    function Page() {
      const [typed, setTyped] = useState("");
      const { id } = useParams();
      return (
        <>
          <input aria-label="draft" value={typed} onChange={(e) => setTyped(e.target.value)} />
          <Link to="/item/2">next</Link>
          <p>item {id}</p>
        </>
      );
    }
    render(
      <MemoryRouter initialEntries={["/item/1"]}>
        <Routes>
          <Route
            path="/item/:id"
            element={
              <RouteBoundary>
                <Page />
              </RouteBoundary>
            }
          />
        </Routes>
      </MemoryRouter>,
    );

    fireEvent.change(screen.getByLabelText("draft"), { target: { value: "kept" } });
    fireEvent.click(screen.getByRole("link", { name: "next" }));

    expect(screen.getByText("item 2")).toBeTruthy();
    expect((screen.getByLabelText("draft") as HTMLInputElement).value).toBe("kept");
  });
});
